## 概要

本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

### 機能追加・対応範囲の拡大

- **Inline C++**: `[InlineCpp]` と `[InlineCppPreamble]` を追加。ネイティブ版では C++ 本体を直接呼び、CoreCLR では元の C# 本体を実行できます。直接呼び出しに加え、デリゲート、関数ポインター、リフレクションにも対応します。
- **メソッドごとの最適化**: `[ForceInlining]` を追加し、小さな `AggressiveInlining` メソッドもネイティブで強制インライン化します。単独の `[HotPath]` はジェネリックの特殊化のみを行い、速度優先のビルド指定は `[HotPath(OptimizationLevel = HotPathOptimizationLevel.Speed)]` に分かれました。
- **純 C# の Zstandard**: `DnZstd` を同梱し、圧縮・展開と辞書学習に対応しました。既存のネイティブ版にも切り替えられます。Brotli は入力検証を維持したままデコードを高速化しました。
- **AOT リフレクション**: 組み込みに置き換わるメソッドを、デリゲート・関数ポインター・リフレクション経由でも呼べる範囲を拡大しました。選択されたプロパティやプリミティブの型付きメソッド検索、静的に確定する `Task.FromResult<T>`、`TypeInfo` API などに対応します。
- **.NET API**: `GC.AllocateArray<T>` と `GCSettings`（固定の互換値）、`RuntimeHelpers.RunClassConstructor` の実行時型ハンドルと `PrepareMethod`、JIT 統計 API（AOT では 0）、型が既知の場合の実行時フィールド名による `Marshal.OffsetOf`、`TaskCompletionSource` の例外コレクション指定、`Int32.IsEvenInteger` / `IsOddInteger` をサポートしました。
- **ライブラリ互換性の検証**: MessagePack-CSharp と MasterMemory の既存検証を v4 に更新しました。

### 主な修正

- **Godot のエクスポート**: プロジェクトが ReadyToRun を要求していると ILDiet が変換用アセンブリを処理できなかった問題を修正しました。また、`_EnterTree` の時点でメインスレッドの `SynchronizationContext` を取得できるようにしました。
- **Web（wasm32）の誤動作**: ネイティブ整数が分岐の合流で誤った幅になる問題と、長い数値の解析・丸めで誤った値を返す問題を修正しました。Brotli の既定デコーダーが wasm32 で展開に失敗する問題や、GCC の最適化で圧縮・展開の状態が壊れる問題も修正しました。
- **ネイティブ変換と実行時の互換性**: Windows で一部の型付き GCHandle が生成 C++ のコンパイルエラーを引き起こす問題を修正しました。このほか、`Task.CompletedTask` のキャッシュ、例外の表示、数値整形、カルチャ、ボックス化とリフレクションを修正し、解決できない型は別の型で代用せず診断します。

全コミットは <https://github.com/takuma-komatsu/dn2cpp/compare/4d3b449b4460f7700b73b7fd02f2795f92d7e46a...@@DOCS_REF@@> を参照してください。

## ダウンロード

配布ファイルは、このページ下部の **Assets** 一覧からダウンロードしてください。`SHA256SUMS.txt` と照合する手順は[ダウンロードファイルの検証](https://github.com/takuma-komatsu/dn2cpp/blob/@@DOCS_REF@@/docs/EDITOR-GUIDE.ja.md#ダウンロードファイルの検証)にあります。

<!--lane:!editor-windows-->このリリースには **Windows エディタが含まれていません**。ホストプラットフォームとしてはバックエンド自体が対応しています。

インストール、動作要件、エクスポート手順、トラブルシューティング、既知の制限、ライセンスは[エディタ利用ガイド](https://github.com/takuma-komatsu/dn2cpp/blob/@@DOCS_REF@@/docs/EDITOR-GUIDE.ja.md)を参照してください。リンク先は本リリースを切った時点のコミットに固定されています。

<!--lane:editor-linux-->Linux エディタは Ubuntu 24.04 LTS（x86_64）を最低対応とします。アーカイブを展開し、Linux 向けエクスポートでは同梱の `templates/linux_template.x86_64` をカスタムリリーステンプレートに指定してください。

<!--lane:editor-windows-->Windows ゲームのエクスポートには、対応する Godot バージョンの公式 .NET エクスポートテンプレートを使用してください。

<!--lane:web-->Web ゲームのエクスポートには、Assets の `godot-<リリース名>-web-templates.zip` を展開し、内側の `godot_web_release.zip` と `godot_web_debug.zip` を Web プリセットの「カスタムテンプレート → リリース / デバッグ」にそれぞれ指定してください。

## Provenance

| | |
|---|---|
| エンジンの provenance | `@@ENGINE_PROVENANCE@@` |
| dn2cpp のコミット | `@@DN2CPP_COMMIT@@` |
<!--lane:web-->| Web テンプレートのビルドに使用 | emcc `@@EMCC@@`（Emscripten `@@EMSDK_VERSION@@`） |
<!--lane:macos-->| macOS テンプレートの抽出元 | upstream `macos.zip`、sha256 `@@UPSTREAM_MACOS_SHA256@@` |
