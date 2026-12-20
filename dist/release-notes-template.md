## 概要

@@CHANNEL@@
本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

### Compile-time method evaluation

- Added `[ConstExpr]` and `[ConstEval]` for eligible static methods with literal arguments and integer results. `[ConstExpr]` folds supported calls during dn2cpp transpilation but keeps a runtime fallback. `[ConstEval]` requires folding and emits no runtime method body. This does not change what C# accepts as a `const` initializer. ([dn2cpp#1122](https://github.com/takuma-komatsu/dn2cpp/pull/1122), [examples and limits](https://github.com/takuma-komatsu/dn2cpp/blob/@@DOCS_REF@@/README.md#compile-time-method-evaluation))

### Bug fixes

- Fixed incorrect numeric results from some integer-to-floating-point and checked conversions by honoring the signedness encoded in IL. ([dn2cpp#1128](https://github.com/takuma-komatsu/dn2cpp/pull/1128))
- Fixed generic `new T()` when `T` is `System.Object`: it now creates an actual object. ([dn2cpp#1126](https://github.com/takuma-komatsu/dn2cpp/pull/1126))

### Documentation

- Clarified reflection trimming: a retained table enumerates only the rows that were kept, and querying a removed table still fails. This documents the existing behavior. ([dn2cpp#1130](https://github.com/takuma-komatsu/dn2cpp/pull/1130))

**HotUpdate:** Rebuild the base and bake patches with the same dn2cpp version.

See the [full dn2cpp commit diff](https://github.com/takuma-komatsu/dn2cpp/compare/6d496ed1aa6ce8a9c45d1015542b2c974cd1ca2c...@@DOCS_REF@@).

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
