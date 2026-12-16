## 概要

@@CHANNEL@@
本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

安定版の前回リリースは `4.7.2-dn2cpp.18.0` です。4.8.0 Experimental は初回のため、同じ安定版を比較の基準にしています。

### 機能追加・対応範囲の拡大

- **Godot 4.8.0 Experimental（4.8.0 版のみ）**: 上流の Godot 4.8 stable に対応しました。4.7.2 版は従来のエンジンを使います。両方を使う場合は別フォルダーに展開し、エディタ・Godot.NET.Sdk・エクスポートテンプレートを同じ版にそろえてください。4.8.0 へ移す C# プロジェクトは Godot.NET.Sdk 4.8.0 と .NET 10 を使います。
- **.NET ライブラリからのネイティブ呼び出し**: 通常の P/Invoke は、個別に登録せず、アプリ側と同じ仕組みで解決・マーシャリングします。Windows の `CryptProtectMemory` などを利用できます。CoreCLR 専用の内部呼び出しは対象外です。
- **生成バイナリのサイズ削減**: Godot のコールバック用に重複して出力していた関数ポインターをまとめ、生成データを減らしました。

### 主な修正

- **構造体の等価比較**: 独自の `Equals` を持たない構造体を、フィールドの値に基づいて比較・ハッシュ化します。`Godot.Collections.Array` に対する LINQ で、アプリが直接使っていない `IndexOf` の比較処理が原因で Web へ書き出せなくなる問題も解消しました。
- **Apple プラットフォームでの TCP 接続**: 接続の再試行が実際には失敗していても、成功と報告される場合があった問題を修正しました。

変更の全体は [dn2cpp のコミット差分](https://github.com/takuma-komatsu/dn2cpp/compare/6f61a2f5f0e28e7909a65f302755714f6d8f76b5...@@DOCS_REF@@) を参照してください。Godot フォークの差分: [4.7.2 安定版](https://github.com/takuma-komatsu/godot-dn2cpp/compare/0300379db39b4f52419cf9aa6ddb2fd1a64187dc...ab9f92f22ebadad15d539189de53e1e35c7a5e66) / [4.8.0 Experimental](https://github.com/takuma-komatsu/godot-dn2cpp/compare/0300379db39b4f52419cf9aa6ddb2fd1a64187dc...6578f11fe376cbf5bb9418070bfe2eda39f371dd)。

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
