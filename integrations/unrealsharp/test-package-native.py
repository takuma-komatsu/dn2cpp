#!/usr/bin/env python3
import importlib.util
import json
from pathlib import Path
import os
import struct
import subprocess
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location('package_native', Path(__file__).with_name('package-native.py'))
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class NativePackagingTests(unittest.TestCase):
    def test_android_build_and_elf_contract(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            managed = root / 'publish'
            managed.mkdir()
            for name in (*module.PLUGIN_ASSEMBLIES, 'Game'):
                (managed / (name + '.dll')).touch()
            (managed / 'Game.LoadOrder.json').write_text(json.dumps({'Priority': 0, 'Collectible': False, 'LoadOrder': ['Game']}))
            cli = root / 'src/Dn2Cpp.Cli/bin/Release/net11.0/dn2cpp.dll'
            cli.parent.mkdir(parents=True)
            cli.touch()
            config = root / 'DefaultUnrealSharp.ini'
            config.write_text('[/Script/UnrealSharpCore.CSUnrealSharpSettings]\nPackagingBackend=Dn2Cpp\n')
            archive = root / 'project'
            editor_dll = archive / 'Binaries/Managed/net10.0/Editor.dll'
            editor_dll.parent.mkdir(parents=True)
            editor_dll.write_bytes(b'editor-only')
            ndk = root / 'ndk'
            toolchain = ndk / 'build/cmake/android.toolchain.cmake'
            readelf = ndk / 'toolchains/llvm/prebuilt/host/bin/llvm-readelf'
            strip = readelf.with_name('llvm-strip')
            toolchain.parent.mkdir(parents=True)
            readelf.parent.mkdir(parents=True)
            toolchain.touch()
            readelf.touch()
            strip.touch()
            calls = []

            def run(*args):
                args = [str(arg) for arg in args]
                calls.append(args)
                if args[:2] == ['cmake', '--build']:
                    Path(args[2]).mkdir(parents=True, exist_ok=True)
                    (Path(args[2]) / 'libUnrealSharpGame.so').write_bytes(b'with-debug')
                elif args[0] == str(strip):
                    self.assertEqual(args[1], '--strip-debug')
                    self.assertEqual(Path(args[2]).read_bytes(), b'with-debug')
                    Path(args[2]).write_bytes(b'stripped')

            def inspect(args, text):
                self.assertEqual(Path(args[-1]).read_bytes(), b'stripped')
                if '-h' in args:
                    return 'Class: ELF64\nType: DYN (Shared object file)\nMachine: AArch64\n'
                if '-lW' in args:
                    return 'Program Headers:\n  LOAD 0x000000 0x000000 0x000000 0x1000 0x1000 R E 0x4000\n  LOAD 0x001000 0x001000 0x001000 0x1000 0x1000 RW 0x4000\n'
                if '--dyn-syms' in args:
                    return '\n'.join(f'  {index}: 000000 0 FUNC GLOBAL DEFAULT 12 {name}'
                        for index, name in enumerate(sorted(module.ABI_EXPORTS)))
                return ' 0x0000000000000001 (NEEDED) Shared library: [libc.so]\n'

            arguments = ['package-native.py', '--platform', 'Android', '--dn2cpp-root', str(root),
                '--managed', str(managed), '--archive', str(archive), '--work', str(root / 'work'),
                '--configuration', 'Development', '--unrealsharp-config', str(config)]
            with patch.dict(os.environ, {'ANDROID_NDK_ROOT': str(ndk)}), patch('sys.argv', arguments), \
                    patch.object(module, 'run', run), patch.object(module.shutil, 'which', return_value='/tool'), \
                    patch.object(module.subprocess, 'check_output', side_effect=inspect):
                module.main()
            self.assertIn('-DCMAKE_TOOLCHAIN_FILE=' + str(toolchain), calls[1])
            self.assertIn('-DANDROID_ABI=arm64-v8a', calls[1])
            self.assertIn('-DANDROID_PLATFORM=android-26', calls[1])
            self.assertIn('-DANDROID_STL=c++_static', calls[1])
            self.assertNotIn('-DCMAKE_OSX_ARCHITECTURES=arm64', calls[1])
            self.assertEqual(calls[3], [str(strip), '--strip-debug', str(Path(calls[2][2]) / 'libUnrealSharpGame.so')])
            self.assertTrue((archive / 'Binaries/Android/arm64-v8a/libUnrealSharpGame.so').exists())
            self.assertEqual((archive / 'Binaries/Android/arm64-v8a/libUnrealSharpGame.so').read_bytes(), b'stripped')
            self.assertTrue((archive / 'Binaries/Managed/net10.0/Game.LoadOrder.json').exists())
            self.assertTrue((archive / 'Binaries/Managed/net10.0/UnrealSharpBuild.flag').exists())
            self.assertEqual(editor_dll.read_bytes(), b'editor-only')
            self.assertFalse(any(call[0] in ('codesign', 'install_name_tool') for call in calls))
            native = archive / 'Binaries/Android/arm64-v8a/libUnrealSharpGame.so'
            with patch.object(module.subprocess, 'check_output', side_effect=lambda args, text: inspect(args, text).replace('AArch64', 'x86-64')):
                with self.assertRaisesRegex(SystemExit, 'AArch64 ELF64'):
                    module.validate_android_library(native, readelf)
            with patch.object(module.subprocess, 'check_output', side_effect=lambda args, text: inspect(args, text).replace('RW 0x4000', 'RW 0x1000')):
                with self.assertRaisesRegex(SystemExit, '16 KiB PT_LOAD alignment'):
                    module.validate_android_library(native, readelf)
            with patch.object(module.subprocess, 'check_output', side_effect=lambda args, text: inspect(args, text).replace('dn2cpp_unrealsharp_tick', 'missing')):
                with self.assertRaisesRegex(SystemExit, 'lacks UnrealSharp ABI exports'):
                    module.validate_android_library(native, readelf)
            with patch.object(module.subprocess, 'check_output', side_effect=lambda args, text: inspect(args, text).replace('[libc.so]', '[libc++_shared.so]')):
                with self.assertRaisesRegex(SystemExit, 'Unstaged Android native dependency'):
                    module.validate_android_library(native, readelf)

    def test_builds_game_and_stages_only_native_and_manifests(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            managed = root / 'input/custom-publish-folder'
            managed.mkdir(parents=True)
            game = 'Game\u65e5'
            for name in (*module.PLUGIN_ASSEMBLIES, game):
                (managed / (name + '.dll')).touch()
            user_record = {'Priority': 0, 'Collectible': False, 'LoadOrder': [game]}
            (managed / 'UserCode.LoadOrder.json').write_text(json.dumps(user_record, ensure_ascii=False), encoding='utf-8')
            cli = root / 'src/Dn2Cpp.Cli/bin/Release/net11.0/dn2cpp.dll'
            cli.parent.mkdir(parents=True)
            cli.touch()
            config = root / 'DefaultUnrealSharp.ini'
            config.write_text('[/Script/UnrealSharpCore.CSUnrealSharpSettings]\nPackagingBackend=Dn2Cpp\n')
            calls = []
            def run(*args):
                args = [str(arg) for arg in args]
                calls.append(args)
                if args[:2] == ['cmake', '--build']:
                    output = Path(args[2]) / 'libUnrealSharpGame.dylib'
                    output.parent.mkdir(parents=True)
                    output.touch()
            arguments = ['package-native.py', '--dn2cpp-root', str(root), '--managed', str(managed),
                '--archive', str(root / 'archive'), '--work', str(root / 'work'), '--configuration', 'Development', '--unrealsharp-config', str(config)]
            with patch('sys.argv', arguments), patch.object(module, 'run', run), patch.object(module.shutil, 'which', return_value='/tool'), patch.object(module.subprocess, 'check_output', return_value='library:\n\t@rpath/libUnrealSharpGame.dylib (id)\n\t/usr/lib/libSystem.B.dylib (system)\n'):
                module.main()
            self.assertEqual(calls[0][2], str((managed / (game + '.dll')).resolve()))
            self.assertIn('--auto-ref', calls[0])
            self.assertIn('--unrealsharp-load-order', calls[0])
            self.assertIn('-DCMAKE_BUILD_TYPE=RelWithDebInfo', calls[1])
            self.assertTrue((root / 'archive/Binaries/Mac/libUnrealSharpGame.dylib').exists())
            user_manifest = root / 'archive/Binaries/Managed/net10.0/UserCode.LoadOrder.json'
            self.assertEqual(json.loads(user_manifest.read_text(encoding='utf-8')), user_record)
            plugin_manifest = root / 'archive/Binaries/Managed/net10.0' / module.PLUGIN_MANIFEST
            self.assertEqual(json.loads(plugin_manifest.read_text()), {'Priority': 100, 'Collectible': False, 'LoadOrder': module.PLUGIN_ASSEMBLIES})
            cli_manifests = [Path(calls[0][index + 1]) for index, arg in enumerate(calls[0]) if arg == '--unrealsharp-load-order']
            self.assertEqual(cli_manifests[0].read_bytes(), plugin_manifest.read_bytes())
            self.assertEqual(cli_manifests[1].read_bytes(), user_manifest.read_bytes())
            self.assertFalse((managed / module.PLUGIN_MANIFEST).exists())
            self.assertFalse(list((root / 'archive').rglob('*.dll')))
            for component in ('hostfxr', 'coreclr', 'hostpolicy', 'clrjit'):
                for suffix in ('.dylib', '.so'):
                    runtime_file = root / 'archive' / ('lib' + component + suffix)
                    runtime_file.touch()
                    with self.assertRaisesRegex(SystemExit, 'CLR'):
                        module.validate_native_archive(root / 'archive')
                    runtime_file.unlink()
            contamination = root / 'archive/Binaries/Managed/net10.0/libcoreclr.dylib'
            contamination.touch()
            with patch('sys.argv', arguments), patch.object(module, 'run') as runner:
                with self.assertRaisesRegex(SystemExit, 'CLR'):
                    module.main()
                runner.assert_not_called()
            editor_output = root / 'Binaries/Managed/net10.0/Editor.dll'
            editor_output.parent.mkdir(parents=True)
            editor_output.write_bytes(b'editor-clr')
            app = root / 'RenamedGame.app'
            (app / 'Contents/UE/Game/Binaries/Mac').mkdir(parents=True)
            app_arguments = list(arguments)
            app_arguments[app_arguments.index('--archive') + 1] = str(app)
            app_arguments[app_arguments.index('--configuration') + 1] = 'Shipping'
            def app_run(*args):
                run(*args)
                if str(args[0]) == 'codesign' and str(args[-1]).endswith('.app'):
                    self.assertTrue((app / 'Contents/UE/Game/Binaries/Managed/net10.0/UnrealSharpBuild.flag').exists())
                    self.assertTrue((app / 'Contents/UE/Game/Binaries/Mac/libUnrealSharpGame.dylib').exists())
            with patch('sys.argv', app_arguments), patch.object(module, 'run', app_run), patch.object(module.shutil, 'which', return_value='/tool'), patch.object(module.subprocess, 'check_output', return_value='library:\n\t@rpath/libUnrealSharpGame.dylib (id)\n\t/usr/lib/libSystem.B.dylib (system)\n'):
                module.main()
            self.assertEqual(editor_output.read_bytes(), b'editor-clr')
            self.assertEqual(calls[-1], ['codesign', '--verify', '--deep', '--strict', str(app.resolve())])
            rejected = root / 'rejected'
            rejected_arguments = list(arguments)
            rejected_arguments[rejected_arguments.index('--archive') + 1] = str(rejected)
            with patch('sys.argv', rejected_arguments), patch.object(module, 'run', run), patch.object(module.shutil, 'which', return_value='/tool'), patch.object(module.subprocess, 'check_output', return_value='library:\n\t@rpath/libUnrealSharpGame.dylib (id)\n\t/opt/local/libdependency.dylib (custom)\n'):
                with self.assertRaisesRegex(SystemExit, 'Unstaged native dependency'):
                    module.main()
            self.assertFalse((rejected / 'Binaries').exists())

    def test_backend_and_whole_archive_validation(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            config = root / 'DefaultUnrealSharp.ini'
            config.write_text('[/Script/UnrealSharpCore.CSUnrealSharpSettings]\nPackagingBackend=Clr\n')
            with self.assertRaisesRegex(SystemExit, 'before cooking'):
                module.validate_backend_config(config)
            plugin = root / 'Game.app/Contents/UE/Engine/Plugins/UnrealSharp/Binaries/Managed/net10.0/UnrealSharp.dll'
            plugin.parent.mkdir(parents=True)
            plugin.touch()
            with self.assertRaisesRegex(SystemExit, 'CLR binaries'):
                module.validate_native_archive(root / 'Game.app')
            plugin.unlink()
            module.validate_native_archive(root / 'Game.app')

    def test_win64_cli_ignores_uat_host_without_the_required_runtime(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            bundled = (root / 'UE dotnet.exe').resolve()
            programs = (root / 'Program Files').resolve()
            installed = programs / 'dotnet/dotnet.exe'
            installed.parent.mkdir(parents=True)
            bundled.touch()
            installed.touch()
            cli = root / 'dn2cpp.dll'
            env = {'ProgramW6432': str(programs), 'DN2CPP_DOTNET': ''}
            with patch.dict(os.environ, env), patch.object(module.shutil, 'which', return_value=str(bundled)), patch.object(module.subprocess, 'run') as probe:
                probe.side_effect = [subprocess.CompletedProcess([], 1, stderr='Missing .NET 11'),
                    subprocess.CompletedProcess([], 0, stderr='')]
                self.assertEqual(module.win64_dotnet(cli), installed)
                self.assertEqual([call.args[0] for call in probe.call_args_list],
                    [[str(bundled), str(cli), '--print-runtime-dir'], [str(installed), str(cli), '--print-runtime-dir']])
                with patch.dict(os.environ, {'DN2CPP_DOTNET': str(bundled)}):
                    probe.reset_mock(side_effect=True)
                    probe.return_value = subprocess.CompletedProcess([], 1, stderr='Missing .NET 11')
                    with self.assertRaisesRegex(SystemExit, 'Check DN2CPP_DOTNET'):
                        module.win64_dotnet(cli)
                    self.assertEqual(probe.call_count, 1)

    def test_win64_archive_distinguishes_native_and_managed_pe(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            native = root / 'UnrealSharpGame.dll'
            pe = bytearray(0x188)
            pe[:2] = b'MZ'
            struct.pack_into('<I', pe, 0x3c, 0x80)
            pe[0x80:0x84] = b'PE\0\0'
            struct.pack_into('<HHIIIHH', pe, 0x84, 0x8664, 1, 0, 0, 0, 240, 0x2000)
            struct.pack_into('<H', pe, 0x98, 0x20b)
            struct.pack_into('<I', pe, 0x98 + 108, 16)
            native.write_bytes(pe)
            module.validate_native_archive(root, win64=True)
            with patch.object(module.subprocess, 'check_output', return_value=' '.join(module.ABI_EXPORTS).encode()):
                module.validate_win64_library(native)
            with patch.object(module.subprocess, 'check_output', return_value=b''):
                with self.assertRaisesRegex(SystemExit, 'lacks UnrealSharp ABI exports'):
                    module.validate_win64_library(native)
            runtime = root / 'hostfxr.dll'
            runtime.write_bytes(pe)
            with self.assertRaisesRegex(SystemExit, 'CLR binaries'):
                module.validate_native_archive(root, win64=True)
            runtime.unlink()
            struct.pack_into('<II', pe, 0x98 + 112 + 14 * 8, 0x2000, 72)
            (root / 'renamed.dll').write_bytes(pe)
            with self.assertRaisesRegex(SystemExit, 'CLR binaries'):
                module.validate_native_archive(root, win64=True)

    def test_manifest_order_and_conflicts(self):
        with tempfile.TemporaryDirectory() as directory:
            managed = Path(directory)
            for name in (*module.PLUGIN_ASSEMBLIES, 'Game', 'Glue'):
                (managed / (name + '.dll')).touch()
            for name, priority, assemblies in [('UserCode', 0, ['Game']), ('GlueCode', 100, ['Glue']), ('UnrealSharp', 100, module.PLUGIN_ASSEMBLIES)]:
                (managed / (name + '.LoadOrder.json')).write_text(json.dumps({'Priority': priority, 'Collectible': False, 'LoadOrder': assemblies}))
            records, names = module.load_manifests(managed)
            self.assertEqual(list(records), [module.PLUGIN_MANIFEST, 'GlueCode.LoadOrder.json', 'UserCode.LoadOrder.json'])
            self.assertEqual(names, [*module.PLUGIN_ASSEMBLIES, 'Glue', 'Game'])
            (managed / 'UnrealSharp.Core.dll').unlink()
            with self.assertRaisesRegex(SystemExit, 'missing assembly: UnrealSharp.Core'):
                module.load_manifests(managed)
            (managed / 'UnrealSharp.Core.dll').touch()
            (managed / 'UnrealSharp.LoadOrder.json').write_text(json.dumps({'Priority': 100, 'Collectible': False, 'LoadOrder': ['UnrealSharp.Core']}))
            with self.assertRaisesRegex(SystemExit, 'Conflicting'):
                module.load_manifests(managed)



if __name__ == '__main__':
    unittest.main()
