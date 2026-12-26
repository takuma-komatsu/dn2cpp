## 概要

@@CHANNEL@@
本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

### Code generation and runtime performance

- Reduce virtual/interface dispatch overhead through direct calls and inlining, including single-target delegates, small sets of virtual targets, and compile-time default comparer resolution. Remove redundant receiver null checks, type initializer checks and write barriers where proven unnecessary.
- Speed up arrays, lists, reference access, boxing of reference-free values, portable vector products and shuffles, and string creation, search, comparison and UTF-8 transcoding. Improve integer and floating-point parsing, number formatting and decimal arithmetic/conversions.
- Reduce GC allocation and collection work with per-thread small-object lists, single-block strings, unscanned reference-free arrays and scoped static-root scans on supported native hosts. Improve runtime GC reference handling and foreign-thread registration.

### Concurrency and .NET compatibility

- Improve Monitor locking, CancellationToken polling, thread-pool wakeups, Parallel loop worker reuse, and asynchronous task completion. Preserve Task.Delay deadlines and support nested TaskExtensions.Unwrap.
- Support consuming BlockingCollection enumerables, loaded-assembly enumeration, legacy fixed string pointers, vector-array structural comparisons, additional decimal conversions, TimeSpan microsecond/nanosecond and arithmetic APIs, TimeOnly operations and additional DateTimeOffset APIs.
- Improve numeric formatting, culture/provider handling in Convert and interpolated strings, receiver-aware Encoding.GetString, UTF-16 ordinal case-insensitive ordering, generic type and reference storage resolution, exception semantics and memory ordering.
- Improve Godot binding cache publication and managed-reference safety on concurrent native paths.

### HotUpdate

- Support exception filters in register and stack-code patches.
- The layout ABI policy has changed (14 → 16). **Rebuild the base and bake patches with the same dn2cpp version.** Existing bases and new patches must not be mixed.

### Development verification

- Experimental CRI gates are opt-in for Godot-inclusive pre-merge; the normal non-Godot and hosted smoke scopes are unchanged.

See the [full dn2cpp commit diff](https://github.com/takuma-komatsu/dn2cpp/compare/00f5a5d15ba4c38487e5a93cbc6305d148bcbcb3...@@DOCS_REF@@).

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
