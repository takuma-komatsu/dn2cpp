## 概要

@@CHANNEL@@
本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

Thanks to @xob0t for the reports.

### .NET API support

- Direct `char.Equals(char)` and `char.GetHashCode()` calls now work. ([dn2cpp#1102](https://github.com/takuma-komatsu/dn2cpp/pull/1102))
- Added support for `CultureInfo.DefaultThreadCurrentCulture` and `CultureInfo.DefaultThreadCurrentUICulture`. The formatting and UI defaults can be set or cleared independently. ([dn2cpp#1105](https://github.com/takuma-komatsu/dn2cpp/pull/1105))
- Added support for `Assembly.GetAssembly(Type)` and for reading and writing `Exception.HelpLink`. ([dn2cpp#1106](https://github.com/takuma-komatsu/dn2cpp/pull/1106), [dn2cpp#1107](https://github.com/takuma-komatsu/dn2cpp/pull/1107))
- `CultureInfo.TextInfo` now keeps its own custom list separator and supports cloning and read-only copies. Invariant character, string, `Rune`, and title casing are supported; locale-specific casing is still unsupported. ([dn2cpp#1111](https://github.com/takuma-komatsu/dn2cpp/pull/1111))

### Performance

- Reflection scans packed methods, fields, properties, events, and constructors without repeatedly decoding earlier records. Exact `Type.GetType` name lookup and lookup of already-retained types through `MakeArrayType` and `MakeGenericType` are faster in the targeted paths. ([dn2cpp#1113](https://github.com/takuma-komatsu/dn2cpp/pull/1113), [dn2cpp#1116](https://github.com/takuma-komatsu/dn2cpp/pull/1116), [dn2cpp#1117](https://github.com/takuma-komatsu/dn2cpp/pull/1117), [dn2cpp#1119](https://github.com/takuma-komatsu/dn2cpp/pull/1119), [dn2cpp#1120](https://github.com/takuma-komatsu/dn2cpp/pull/1120))
- Avoided allocations for boxes used only by a local null test or immediately discarded. Stores of structs containing references now reuse the checked element address, including in multidimensional arrays. ([dn2cpp#1114](https://github.com/takuma-komatsu/dn2cpp/pull/1114), [dn2cpp#1118](https://github.com/takuma-komatsu/dn2cpp/pull/1118))

### Bug fixes

- Fixed garbage-collector lifetime issues that could lose live references during reference stores or while reversing large arrays of structs containing references. Fixed a race when initializing the host culture. ([dn2cpp#1099](https://github.com/takuma-komatsu/dn2cpp/pull/1099), [dn2cpp#1100](https://github.com/takuma-komatsu/dn2cpp/pull/1100), [dn2cpp#1101](https://github.com/takuma-komatsu/dn2cpp/pull/1101))
- `Type.GetType` and `Assembly.GetType` now resolve retained types with Unicode names. `Type.GetType(null)` and null assignments to `CurrentCulture` or `CurrentUICulture` now throw `ArgumentNullException`. ([dn2cpp#1103](https://github.com/takuma-komatsu/dn2cpp/pull/1103), [dn2cpp#1109](https://github.com/takuma-komatsu/dn2cpp/pull/1109), [dn2cpp#1110](https://github.com/takuma-komatsu/dn2cpp/pull/1110))
- Fixed file-name extraction from drive-relative paths on Windows and made `--cut` apply when a constrained call resolves to a managed implementation. ([dn2cpp#1108](https://github.com/takuma-komatsu/dn2cpp/pull/1108), [dn2cpp#1104](https://github.com/takuma-komatsu/dn2cpp/pull/1104))

### Developer tooling

- Added opt-in Windows x64 self-hosting with MinGW-w64 GCC 15.2 UCRT. The default remains MSVC; this does not add MinGW support for Godot exports or distribution builds. ([dn2cpp#1121](https://github.com/takuma-komatsu/dn2cpp/pull/1121))

**HotUpdate:** The runtime layout contract has changed. Rebuild the base image and re-bake your patches; patches baked for the previous base are not compatible with a newly built base.

See the [full dn2cpp commit diff](https://github.com/takuma-komatsu/dn2cpp/compare/c3c99b0f68b82a31ccfc510572cffb3eab2582a2...@@DOCS_REF@@).

## ダウンロード

配布ファイルは、このページ下部の **Assets** 一覧からダウンロードしてください。`SHA256SUMS.txt` と照合する手順は[ダウンロードファイルの検証](https://github.com/takuma-komatsu/dn2cpp/blob/@@DOCS_REF@@/docs/EDITOR-GUIDE.ja.md#ダウンロードファイルの検証)にあります。

<!--lane:!editor-windows-->このリリースには **Windows エディタが含まれていません**。ホストプラットフォームとしてはバックエンド自体が対応しています。

インストール、動作要件、エクスポート手順、トラブルシューティング、既知の制限、ライセンスは[エディタ利用ガイド](https://github.com/takuma-komatsu/dn2cpp/blob/@@DOCS_REF@@/docs/EDITOR-GUIDE.ja.md)を参照してください。リンク先は本リリースを切った時点のコミットに固定されています。

<!--lane:editor-linux-->Linux エディタは Ubuntu 24.04 LTS（x86_64）を最低対応とします。アーカイブを展開し、Linux 向けエクスポートでは同梱の `templates/linux_template.x86_64` をカスタムリリーステンプレートに指定してください。

<!--lane:editor-windows-->Windows ゲームのエクスポートには、対応する Godot バージョンの公式 .NET エクスポートテンプレートを使用してください。

<!--lane:web-->Web ゲームのエクスポートには、Assets の `godot-<リリース名>-web-templates.zip` を展開し、内側の `godot_web_release.zip` と `godot_web_debug.zip` を Web プリセットの「カスタムテンプレート → リリース / デバッグ」にそれぞれ指定してください。

<!--lane:macos-->macOS ゲームのエクスポートには、Assets の `godot-<リリース名>-macos-arm64-template.zip` を展開せずに、カスタムテンプレートのリリース／デバッグ両方に指定してください。

## Provenance

| | |
|---|---|
| エンジンの provenance | `@@ENGINE_PROVENANCE@@` |
| dn2cpp のコミット | `@@DN2CPP_COMMIT@@` |
<!--lane:web-->| Web テンプレートのビルドに使用 | emcc `@@EMCC@@`（Emscripten `@@EMSDK_VERSION@@`） |
<!--lane:macos-->| macOS テンプレートのビルド元 | Godot フォーク `@@MACOS_FORK_COMMIT@@`（arm64 リリース／デバッグ） |
