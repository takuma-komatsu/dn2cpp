#!/usr/bin/env python3
"""Install only the pinned SDK in a fresh CI root; never add latest LTS runtime."""
import argparse
import hashlib
import http.client
import os
from pathlib import Path
import subprocess
import shutil
import sys
import tempfile
import time
import urllib.error
import urllib.request

SDK = '11.0.100'
RUNTIME = '11.0.0'
# Bundled SDK/runtime pairs from Microsoft's release metadata:
# https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json
PROFILES = {'ci': (SDK, RUNTIME), 'culture': ('11.0.100', '11.0.0')}
INSTALLER_COMMIT = 'e5cf1dd2d1540ed05ac84f8eb8c5cdec2807621e'
INSTALLER_HASHES = {
    'sh': '082f7685e156738a1b2e2ed8381a621870d4ce8e8c59278034556f05c186eb2e',
    'ps1': '3bb07bc8025211836c1e4f9d3f6a044e55b1fb6eec518a6c78851d04e210442b',
}
# The statuses that curl --retry, used by the other CI downloads, tries again.
TRANSIENT_STATUSES = (408, 429, 500, 502, 503, 504)


def download(url):
    """Return the content of url. A host that is busy for a moment must not fail a CI job."""
    for delay in (2, 5, 15, None):
        try:
            with urllib.request.urlopen(url, timeout=60) as response:
                return response.read()
        except (OSError, http.client.HTTPException) as error:
            lasting = isinstance(error, urllib.error.HTTPError) and error.code not in TRANSIENT_STATUSES
            if lasting or delay is None:
                raise RuntimeError(f'Download failed: {url}: {error}') from error
            print(f'{error}; trying {url} again in {delay} s', file=sys.stderr, flush=True)
        time.sleep(delay)


def installer_command(script, install, windows, sdk=SDK):
    if windows:
        powershell = shutil.which('pwsh')
        if not powershell:
            raise RuntimeError('PowerShell Core (pwsh) is required on the Windows runner')
        return [str(Path(powershell).resolve()), '-NoLogo', '-NoProfile', '-NonInteractive',
                '-File', str(script), '-Version', sdk, '-InstallDir', str(install), '-NoPath']
    return ['bash', str(script), '--version', sdk, '--install-dir', str(install), '--no-path']


def install_reference(environment, profile='ci'):
    sdk_version, runtime_version = PROFILES[profile]
    # Require CI output files before doing any network or filesystem work.
    runner_temp = Path(environment['RUNNER_TEMP']).resolve()
    env_file, path_file = Path(environment['GITHUB_ENV']), Path(environment['GITHUB_PATH'])
    windows = sys.platform == 'win32'
    extension = 'ps1' if windows else 'sh'
    work = Path(tempfile.mkdtemp(prefix=f'dn2cpp-{profile}-reference-', dir=runner_temp))
    install = work / 'dotnet'
    script = work / f'dotnet-install.{extension}'
    url = f'https://raw.githubusercontent.com/dotnet/install-scripts/{INSTALLER_COMMIT}/src/{script.name}'
    data = download(url)
    if hashlib.sha256(data).hexdigest() != INSTALLER_HASHES[extension]:
        raise RuntimeError(f'Pinned dotnet installer checksum mismatch: {url}')
    script.write_bytes(data)
    selected = dict(environment)
    selected.update(DOTNET_ROOT=str(install), DOTNET_MULTILEVEL_LOOKUP='0')
    # Apphosts prefer architecture-specific ROOT variables over DOTNET_ROOT.
    for architecture in ('X64', 'ARM64', 'X86'):
        selected[f'DOTNET_ROOT_{architecture}'] = str(install)
    if windows:
        # The installer unpacks a tarball with the first tar on PATH; Git Bash
        # supplies GNU tar, which reads a drive-letter path as a remote host.
        selected['DOTNET_INSTALL_SKIP_TAR'] = '1'
    subprocess.run(installer_command(script, install, windows, sdk_version), env=selected, check=True)
    dotnet = install / ('dotnet.exe' if windows else 'dotnet')
    sdk = subprocess.check_output([str(dotnet), '--version'], env=selected).strip()
    runtimes = subprocess.check_output([str(dotnet), '--list-runtimes'], env=selected)
    versions = [line.split()[1] for line in runtimes.splitlines()
                if line.startswith(b'Microsoft.NETCore.App ')]
    if sdk != sdk_version.encode('ascii') or versions != [runtime_version.encode('ascii')]:
        raise RuntimeError(f'Unexpected isolated SDK/runtime: sdk={sdk!r}, runtimes={runtimes!r}')
    # For the optional culture gate, check-culture-reference.sh also verifies
    # the actual CLR Environment.Version and ICU, not just installed inventories.
    exports = ['DOTNET_ROOT', 'DOTNET_MULTILEVEL_LOOKUP', 'DOTNET_ROOT_X64',
               'DOTNET_ROOT_ARM64', 'DOTNET_ROOT_X86']
    with env_file.open('a', encoding='utf-8', newline='\n') as stream:
        for key in exports:
            stream.write(f'{key}={selected[key]}\n')
    with path_file.open('a', encoding='utf-8', newline='\n') as stream:
        stream.write(str(install) + '\n')
    print(f'Installed {profile} exact SDK {sdk_version}, CoreLib {runtime_version} at {install}')
    return install


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--profile', choices=PROFILES, default='ci')
    install_reference(os.environ, parser.parse_args().profile)
