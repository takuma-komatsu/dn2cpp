#!/usr/bin/env python3
"""Exercise the editor's option and argument code without launching native builds."""
import argparse
import os
import pathlib
import re
import subprocess
from xml.sax.saxutils import escape

parser = argparse.ArgumentParser(allow_abbrev=False)
parser.add_argument('fork', type=pathlib.Path)
parser.add_argument('output', type=pathlib.Path)
parser.add_argument('--require-runtime-il', action='store_true', help='Fail if the fork lacks Runtime IL export support')
args = parser.parse_args()
fork, output = args.fork, args.output
tfm = os.environ.get('TFM', 'net11.0')
source_dir = fork / 'modules/mono/editor/GodotTools/GodotTools/Export'
plugin = (source_dir / 'ExportPlugin.cs').read_text(encoding='utf-8')
exporter = (source_dir / 'Dn2CppExporter.cs').read_text(encoding='utf-8')


def method(source, signature):
    start = source.index(signature)
    # Every method ends at this class indentation, including nested lambdas.
    end = source.index('\n        }', start) + len('\n        }')
    return source[start:end].replace('public override ', 'public ')


options = method(plugin, 'public override Godot.Collections.Array<Godot.Collections.Dictionary> _GetExportOptions(')
visibility = method(plugin, 'public override bool _GetExportOptionVisibility(')
transpile = method(exporter, 'private void Transpile(')
read_start = plugin.index('            Variant ilPrestrippingOption =')
read_end = plugin.index('            bool keepWebSymbols =', read_start)
read_options = plugin[read_start:read_end]
# Pin the handoff through BuildDropIn: the extracted methods must be the ones the
# real export invokes, with the same resolved options.
assert re.search(r'BuildDropIn\([^;]+ilPrestripping, optimizationOptions,\s+extraTranspileArgs, extraILDietArgs\);', plugin)
assert re.search(r'Transpile\(publishOutputDir, assemblyName, ilDir, genDir, ilPrestripping, optimizationOptions,\s+extraTranspileArgs, extraILDietArgs\);', exporter)
wasm_configure = re.search(
    r'            if \(targetsWeb\)\s*\{\s*(?://[^\n]*\n\s*)*'
    r'optimizationOptions\.AppendWasmConfigureArguments\(configureArgs\);', exporter)
assert wasm_configure, 'Web configure must receive the resolved optimization level'

fixture = pathlib.Path(__file__).with_suffix('.cs').read_text(encoding='utf-8')
for marker, source in [('OPTIONS', options), ('VISIBILITY', visibility), ('TRANSPILE', transpile),
                       ('READ_OPTIONS', read_options), ('WASM_CONFIGURE', wasm_configure.group(0) + '\n            }')]:
    fixture = fixture.replace('// INSERT_' + marker, source)
output.mkdir(parents=True, exist_ok=True)
(output / 'Program.cs').write_text(fixture, encoding='utf-8')
helper = escape(str((source_dir / 'Dn2CppOptimizationOptions.cs').resolve()), {'"': '&quot;'})
(output / 'ExportOptions.csproj').write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>{tfm}</TargetFramework>
    <NuGetAudit>false</NuGetAudit><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup><Compile Include="{helper}" Link="Dn2CppOptimizationOptions.cs" /></ItemGroup>
</Project>
''', encoding='utf-8')
fixture_args = [str(output.resolve() / 'work')]
if args.require_runtime_il:
    fixture_args.append('--require-runtime-il')
subprocess.run(['dotnet', 'run', '--project', str(output / 'ExportOptions.csproj'), '-c', os.environ.get('CONFIG', 'Release'), '--', *fixture_args], check=True)
