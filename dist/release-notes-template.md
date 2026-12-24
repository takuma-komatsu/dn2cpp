## 概要

@@CHANNEL@@
本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

### Vector and runtime compatibility

- Expanded portable .NET SIMD support, including concrete vector scalar access, geometry, square roots, scalar division, vector constants, sequences, permutations, conversions, aligned memory access and formatting. Improved signedness, floating-point rounding and exception behavior across native and Web backends. ([dn2cpp#1135](https://github.com/takuma-komatsu/dn2cpp/pull/1135), [#1136](https://github.com/takuma-komatsu/dn2cpp/pull/1136))
- Improved compatibility with current .NET libraries: bounded `SemaphoreSlim.WaitAsync(int)`, asynchronous task scheduling and cancellation, span-based `DateTimeOffset.TryParse`, and retained delegate wrappers. Fixed protected-loop backedge lowering. ([dn2cpp#1138](https://github.com/takuma-komatsu/dn2cpp/pull/1138))

### Internal maintainability and verification

- Consolidated shared logic throughout the transpiler, ILDiet, native runtime, reflection, threading, marshalling, HotUpdate and Godot bindings. Completed 68 targeted maintenance issues, reducing duplicated rules without intentionally changing public behavior. ([transpiler stack](https://github.com/takuma-komatsu/dn2cpp/stack/1178), [runtime stack](https://github.com/takuma-komatsu/dn2cpp/stack/1232))
- Updated third-party library versions in the compatibility gates, including gRPC, MagicOnion, MemoryPack, MessagePack, LuaCSharp, UniTask, ZLinq, GDTask and CAPCOM.REDox. These are verification dependencies, not additional libraries bundled with exported games. ([dn2cpp#1137](https://github.com/takuma-komatsu/dn2cpp/pull/1137))
- Hardened release packaging and toolchain preflight, and pinned Android tools for nightly smoke tests. ([dn2cpp#1132](https://github.com/takuma-komatsu/dn2cpp/pull/1132), [#1133](https://github.com/takuma-komatsu/dn2cpp/pull/1133), [#1134](https://github.com/takuma-komatsu/dn2cpp/pull/1134))

**HotUpdate:** Rebuild the base and bake patches with the same dn2cpp version.

See the [full dn2cpp commit diff](https://github.com/takuma-komatsu/dn2cpp/compare/712ae100c4268e5e59018e0335863051ef36580f...@@DOCS_REF@@).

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
