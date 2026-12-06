#!/usr/bin/env python3
"""Build and stage the closed Game IL output using the dn2cpp native backend."""
import argparse
import configparser
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tempfile

PLUGIN_ASSEMBLIES = ['UnrealSharp.Binds', 'UnrealSharp.Log', 'UnrealSharp.Core', 'UnrealSharp.Plugins', 'UnrealSharp']
PLUGIN_MANIFEST = '00UnrealSharp.LoadOrder.json'
MANAGED_FRAMEWORK = 'net10.0'
ABI_EXPORTS = {
    'dn2cpp_unrealsharp_initialize',
    'dn2cpp_unrealsharp_register_assembly',
    'dn2cpp_unrealsharp_tick',
    'dn2cpp_unrealsharp_shutdown',
}
ANDROID_SYSTEM_LIBRARIES = {'libc.so', 'libm.so', 'libdl.so', 'liblog.so', 'libz.so', 'libandroid.so'}


def validate_backend_config(path):
    config = configparser.ConfigParser(interpolation=None, strict=False, inline_comment_prefixes=(';',))
    if not config.read(path, encoding='utf-8-sig'):
        raise SystemExit('Missing UnrealSharp project config: ' + str(path))
    if config.get('/Script/UnrealSharpCore.CSUnrealSharpSettings', 'PackagingBackend', fallback='Clr') != 'Dn2Cpp':
        raise SystemExit('Set PackagingBackend=Dn2Cpp in DefaultUnrealSharp.ini before cooking the native archive')


def pe_image(path):
    # The CLR data directory, not the .dll suffix, distinguishes managed PE images.
    with path.open('rb') as image:
        try:
            if image.read(2) != b'MZ':
                raise ValueError()
            image.seek(0x3c)
            image.seek(struct.unpack('<I', image.read(4))[0])
            if image.read(4) != b'PE\0\0':
                raise ValueError()
            machine, _, _, _, _, size, flags = struct.unpack('<HHIIIHH', image.read(20))
            optional = image.read(size)
            directory = {0x10b: 96, 0x20b: 112}[struct.unpack_from('<H', optional)[0]]
            count = struct.unpack_from('<I', optional, directory - 4)[0]
            clr = count > 14 and any(struct.unpack_from('<II', optional, directory + 14 * 8))
            return machine, flags, clr
        except (KeyError, ValueError, struct.error) as error:
            raise SystemExit('Invalid PE image: ' + str(path)) from error


def validate_native_archive(root, win64=False):
    if not root.exists():
        return
    for path in root.rglob('*'):
        if not path.is_file():
            continue
        name, suffix = path.name.lower(), path.suffix.lower()
        clr_host = path.stem.lower() in ('hostfxr', 'coreclr', 'hostpolicy', 'clrjit', 'mscoree', 'clr')
        if win64 and suffix in ('.dll', '.exe'):
            forbidden = clr_host or pe_image(path)[2]
        else:
            forbidden = suffix == '.dll'
        if forbidden or (suffix in ('.dylib', '.so') and any(part in name for part in ('hostfxr', 'coreclr', 'hostpolicy', 'clrjit'))):
            raise SystemExit('Archive contains CLR binaries; use a clean native archive: ' + str(path))


def load_manifests(managed):
    records = {}
    for path in sorted(managed.glob('*.LoadOrder.json')):
        record = json.loads(path.read_text(encoding='utf-8-sig'))
        order = record.get('LoadOrder')
        if not isinstance(order, list) or not all(isinstance(name, str) and name for name in order):
            raise SystemExit('Invalid Game load order: ' + path.name)
        if type(record.get('Priority')) is not int or record.get('Collectible') is not False:
            raise SystemExit('Game load order requires integer Priority and Collectible=false: ' + path.name)
        if any(name in PLUGIN_ASSEMBLIES for name in order):
            if order != PLUGIN_ASSEMBLIES or record['Priority'] != 100:
                raise SystemExit('Conflicting UnrealSharp plugin load order: ' + path.name)
            continue
        if path.name == PLUGIN_MANIFEST:
            raise SystemExit('Reserved plugin manifest name: ' + path.name)
        records[path.name] = record
    if not records or not any(record['LoadOrder'] for record in records.values()):
        raise SystemExit('No Game load-order assemblies found')
    records[PLUGIN_MANIFEST] = {'Priority': 100, 'Collectible': False, 'LoadOrder': PLUGIN_ASSEMBLIES}
    records = dict(sorted(records.items(), key=lambda pair: (-pair[1]['Priority'], pair[0])))
    if next(iter(records)) != PLUGIN_MANIFEST:
        raise SystemExit('Game load order must follow the UnrealSharp plugin manifest')
    names = set()
    ordered_names = []
    for record in records.values():
        for name in record['LoadOrder']:
            if name in names or Path(name).name != name or not (managed / (name + '.dll')).is_file():
                raise SystemExit('Duplicate or missing assembly: ' + name)
            names.add(name)
            ordered_names.append(name)
    return records, ordered_names


def run(*arguments, env=None):
    subprocess.run([str(argument) for argument in arguments], check=True, env=env)


def win64_dotnet_environment(host):
    # ILDiet can launch dotnet by name from the dn2cpp process.
    root = str(host.parent)
    env = dict(os.environ, DOTNET_HOST_PATH=str(host), DOTNET_ROOT=root, DOTNET_ROOT_X64=root)
    env['PATH'] = os.pathsep.join(filter(None, (root, env.get('PATH'))))
    return env


def win64_dotnet(cli):
    override = os.environ.get('DN2CPP_DOTNET')
    if override:
        candidates = [Path(override)]
    else:
        found = shutil.which('dotnet.exe')
        candidates = [Path(found)] if found else []
        for variable in ('ProgramW6432', 'ProgramFiles'):
            if program_files := os.environ.get(variable):
                candidates.append(Path(program_files) / 'dotnet/dotnet.exe')
    errors = []
    # UAT prepends its own .NET SDK; only the dn2cpp subprocess needs .NET 11.
    for host in dict.fromkeys(path.resolve() for path in candidates if path.is_file()):
        try:
            probe = subprocess.run([str(host), str(cli), '--print-runtime-dir'],
                stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True, errors='replace',
                env=win64_dotnet_environment(host))
        except OSError as error:
            errors.append(str(error))
            continue
        if probe.returncode == 0:
            return host
        if probe.stderr.strip():
            errors.append(probe.stderr.strip())
    hint = ('Check DN2CPP_DOTNET.' if override else
        'Install the .NET 11 x64 runtime or set DN2CPP_DOTNET to its dotnet.exe.')
    raise SystemExit('Cannot start the dn2cpp CLI. ' + hint + '\n' + '\n'.join(errors))


def prepare_win64_tools():
    if os.name != 'nt':
        raise SystemExit('Win64 packaging requires a Windows host')
    if not shutil.which('cl.exe'):
        vswhere = Path(os.environ['ProgramFiles(x86)']) / 'Microsoft Visual Studio/Installer/vswhere.exe'
        if not vswhere.is_file():
            raise SystemExit('Install the Visual Studio x64 C++ tools or use the x64 developer prompt')
        install = subprocess.check_output([str(vswhere), '-latest', '-products', '*', '-utf8',
            '-requires', 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64',
            '-property', 'installationPath'], encoding='utf-8').strip()
        if not install:
            raise SystemExit('Visual Studio x64 C++ tools are required for Win64 packaging')
        # UAT can start outside a developer prompt. Import the toolchain for this process only.
        env = subprocess.check_output([os.environ['ComSpec'], '/d', '/u', '/c',
            'call vcvars64.bat >nul && set'], cwd=Path(install) / 'VC/Auxiliary/Build',
            encoding='utf-16-le')
        os.environ.update(line.split('=', 1) for line in env.splitlines() if '=' in line and not line.startswith('='))
    if not shutil.which('cl.exe') or not shutil.which('dumpbin.exe'):
        raise SystemExit('The Win64 compiler and dumpbin are required; use the x64 developer prompt')


def validate_win64_library(native):
    machine, flags, clr = pe_image(native)
    if machine != 0x8664 or not flags & 0x2000 or clr:
        raise SystemExit('Win64 native library must be an x64 native DLL: ' + str(native))
    listing = subprocess.check_output(['dumpbin.exe', '/nologo', '/exports', str(native)])
    exports = set(re.findall(rb'\b(dn2cpp_unrealsharp_[a-z_]+)\b', listing))
    missing = ABI_EXPORTS - {name.decode('ascii') for name in exports}
    if missing:
        raise SystemExit('Win64 native library lacks UnrealSharp ABI exports: ' + ', '.join(sorted(missing)))


def android_tools():
    ndk = Path(os.environ.get('ANDROID_NDK_ROOT', ''))
    toolchain = ndk / 'build/cmake/android.toolchain.cmake'
    readers = sorted((ndk / 'toolchains/llvm/prebuilt').glob('*/bin/llvm-readelf'))
    if not os.environ.get('ANDROID_NDK_ROOT') or not toolchain.is_file() or len(readers) != 1:
        raise SystemExit('Set ANDROID_NDK_ROOT to an installed Android NDK with llvm-readelf and llvm-strip')
    strip = readers[0].with_name('llvm-strip')
    if not strip.is_file():
        raise SystemExit('Android NDK is missing llvm-strip: ' + str(strip))
    return toolchain, readers[0], strip


def validate_android_library(native, readelf):
    header = subprocess.check_output([str(readelf), '-h', str(native)], text=True)
    if not all(re.search(pattern, header) for pattern in (r'Class:\s+ELF64\b', r'Type:\s+DYN\b', r'Machine:\s+AArch64\b')):
        raise SystemExit('Android native library must be an AArch64 ELF64 shared object: ' + str(native))
    segments = subprocess.check_output([str(readelf), '-lW', str(native)], text=True)
    load_alignments = [int(fields[-1], 16) for line in segments.splitlines()
                       if (fields := line.split()) and fields[0] == 'LOAD']
    if not load_alignments or any(align < 0x4000 for align in load_alignments):
        raise SystemExit('Android native library requires 16 KiB PT_LOAD alignment: ' + str(native))
    symbols = subprocess.check_output([str(readelf), '--dyn-syms', str(native)], text=True)
    exports = set()
    for line in symbols.splitlines():
        fields = line.split()
        if len(fields) >= 8 and fields[4] == 'GLOBAL' and fields[5] == 'DEFAULT' and fields[6] != 'UND':
            exports.add(fields[7].split('@', 1)[0])
    missing = ABI_EXPORTS - exports
    if missing:
        raise SystemExit('Android native library lacks UnrealSharp ABI exports: ' + ', '.join(sorted(missing)))
    dynamic = subprocess.check_output([str(readelf), '-d', str(native)], text=True)
    dependencies = set(re.findall(r'\(NEEDED\).*?\[([^]]+)\]', dynamic))
    unknown = dependencies - ANDROID_SYSTEM_LIBRARIES
    if unknown:
        raise SystemExit('Unstaged Android native dependency: ' + ', '.join(sorted(unknown)))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--dn2cpp-root', required=True, type=Path)
    parser.add_argument('--managed', required=True, type=Path)
    parser.add_argument('--archive', required=True, type=Path)
    parser.add_argument('--work', required=True, type=Path)
    parser.add_argument('--configuration', required=True, choices=['Development', 'Shipping'])
    parser.add_argument('--platform', choices=['Mac', 'Android', 'Win64'], default='Mac')
    parser.add_argument('--unrealsharp-config', required=True, type=Path)
    parser.add_argument('--identity', default=os.environ.get('DN2CPP_SIGN_IDENTITY', '-'))
    args = parser.parse_args()
    validate_backend_config(args.unrealsharp_config)
    root, managed, archive, work = [p.resolve() for p in (args.dn2cpp_root, args.managed, args.archive, args.work)]
    if args.platform == 'Mac' and archive.suffix == '.app':
        projects = [path for path in (archive / 'Contents/UE').glob('*')
                    if path.is_dir() and path.name != 'Engine' and (path / 'Binaries').is_dir()]
        if len(projects) != 1:
            raise SystemExit('Select the packaged project directory inside the application')
        archive = projects[0]
    app_bundle = next((parent for parent in (archive, *archive.parents) if parent.suffix == '.app'), None)
    if managed == archive / 'Binaries/Managed' or archive / 'Binaries/Managed' in managed.parents:
        raise SystemExit('Managed input must be outside the staged archive')
    scan_root = app_bundle or archive
    if args.platform in ('Mac', 'Win64'):
        validate_native_archive(scan_root, win64=args.platform == 'Win64')
    managed_stage = archive / 'Binaries/Managed'
    if args.platform == 'Mac' and managed_stage.exists() and any(path.suffix.lower() in ('.dll', '.dylib', '.so') for path in managed_stage.rglob('*')):
        raise SystemExit('Archive already contains CLR binaries; use a clean archive')
    entry = managed / 'UnrealSharp.Plugins.dll'
    cli = root / 'src/Dn2Cpp.Cli/bin/Release/net11.0/dn2cpp.dll'
    if not entry.is_file() or not cli.is_file():
        raise SystemExit('Build the patched Game IL and Release dn2cpp CLI before packaging')
    records, ordered_names = load_manifests(managed)
    entry = managed / (ordered_names[-1] + '.dll')
    platform_tools = ('codesign', 'install_name_tool', 'otool', 'xcrun') if args.platform == 'Mac' else ()
    dotnet = win64_dotnet(cli) if args.platform == 'Win64' else 'dotnet'
    for executable in ('cmake', 'ninja', *platform_tools):
        if shutil.which(executable) is None:
            raise SystemExit('Missing tool: ' + executable)
    if args.platform != 'Win64' and shutil.which(dotnet) is None:
        raise SystemExit('Missing tool: dotnet')
    if args.platform == 'Android':
        toolchain, readelf, strip = android_tools()
    elif args.platform == 'Win64':
        prepare_win64_tools()
    work.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix='native-', dir=work))
    manifest_directory = work / 'manifests'
    manifest_directory.mkdir()
    manifests = []
    for name, record in records.items():
        manifest = manifest_directory / name
        manifest.write_text(json.dumps(record, ensure_ascii=False) + '\n', encoding='utf-8')
        manifests.append(manifest)
    generated = work / 'generated'
    build = work / 'native'
    command = [str(dotnet), str(cli), str(entry), '--auto-ref', '--unrealsharp', '-o', str(generated)]
    for dll in sorted(managed.glob('*.dll')):
        if dll != entry:
            command.extend(['-r', str(dll)])
    for manifest in manifests:
        command.extend(['--unrealsharp-load-order', str(manifest)])
    if args.platform == 'Win64':
        run(*command, env=win64_dotnet_environment(dotnet))
    else:
        run(*command)
    configure = ['cmake', '-S', root / 'runtime', '-B', build, '-G', 'Ninja',
        '-DCMAKE_BUILD_TYPE=' + ('Release' if args.configuration == 'Shipping' else 'RelWithDebInfo')]
    if args.platform == 'Mac':
        compiler = os.environ.get('CMAKE_CXX_COMPILER') or os.environ.get('CXX') or subprocess.check_output(['xcrun', '--sdk', 'macosx', '--find', 'clang++'], text=True).strip()
        sdk = os.environ.get('SDKROOT') or subprocess.check_output(['xcrun', '--sdk', 'macosx', '--show-sdk-path'], text=True).strip()
        configure.extend(['-DCMAKE_OSX_ARCHITECTURES=arm64', '-DCMAKE_CXX_COMPILER=' + compiler, '-DCMAKE_OSX_SYSROOT=' + sdk])
    elif args.platform == 'Android':
        configure.extend(['-DCMAKE_TOOLCHAIN_FILE=' + str(toolchain), '-DANDROID_ABI=arm64-v8a',
            '-DANDROID_PLATFORM=android-26', '-DANDROID_STL=c++_static'])
    else:
        configure.extend(['-DCMAKE_C_COMPILER=cl.exe', '-DCMAKE_CXX_COMPILER=cl.exe'])
    configure.extend(['-DDN2CPP_UNREALSHARP=ON', '-DDN2CPP_APP_NAME=UnrealSharpGame',
        '-DDN2CPP_APP_DIR=' + str(generated)])
    run(*configure)
    run('cmake', '--build', build, '--target', 'UnrealSharpGame')
    library_name, binary_dir = {
        'Mac': ('libUnrealSharpGame.dylib', 'Mac'),
        'Android': ('libUnrealSharpGame.so', 'Android/arm64-v8a'),
        'Win64': ('UnrealSharpGame.dll', 'Win64'),
    }[args.platform]
    native = build / library_name
    if args.platform == 'Mac':
        dependencies = subprocess.check_output(['otool', '-L', str(native)], text=True).splitlines()[2:]
        for line in dependencies:
            dependency = line.strip().split(' (', 1)[0]
            if not dependency.startswith(('/usr/lib/', '/System/Library/')):
                raise SystemExit('Unstaged native dependency: ' + dependency)
        run('install_name_tool', '-id', '@rpath/libUnrealSharpGame.dylib', native)
        run('codesign', '--force', '--sign', args.identity, native)
        run('codesign', '--verify', '--strict', native)
    elif args.platform == 'Android':
        run(strip, '--strip-debug', native)
        validate_android_library(native, readelf)
    else:
        validate_win64_library(native)
    destination = archive / 'Binaries' / binary_dir
    destination.mkdir(parents=True, exist_ok=True)
    shutil.copy2(native, destination / native.name)
    # Native CSPathsUtilities uses the same runtime-version folder as the CLR lane.
    stage = archive / 'Binaries/Managed' / MANAGED_FRAMEWORK
    stage.mkdir(parents=True, exist_ok=True)
    for old in stage.glob('*.LoadOrder.json'):
        old.unlink()
    for manifest in manifests:
        shutil.copy2(manifest, stage / manifest.name)
    (stage / 'UnrealSharpBuild.flag').touch()
    if args.platform in ('Mac', 'Win64'):
        validate_native_archive(scan_root, win64=args.platform == 'Win64')
    else:
        validate_native_archive(destination)
    if args.platform == 'Mac' and app_bundle is not None:
        run('codesign', '--force', '--sign', args.identity, '--preserve-metadata=identifier,entitlements,requirements,flags,runtime', app_bundle)
        run('codesign', '--verify', '--deep', '--strict', app_bundle)


if __name__ == '__main__':
    main()
