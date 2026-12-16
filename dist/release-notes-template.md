## 概要

@@CHANNEL@@
本リリースは、Godot @@BASE_VER@@ に [dn2cpp](https://github.com/takuma-komatsu/dn2cpp)（Unity の IL2CPP 相当の機能を提供する独立したオープンソースプロジェクト）による C# ゲームのネイティブビルド機能を追加したカスタムビルドです。本家（upstream）の Godot では非対応となっている **C# ゲームの Web エクスポートにも対応しています。**

※ 詳細とバグ報告は [dn2cpp リポジトリ](https://github.com/takuma-komatsu/dn2cpp) を参照してください。

## 前回リリース（@@PREV_VERSION@@）からの変更

### 機能追加・対応範囲の拡大

- **Web エクスポートの圧縮**: プリセットで無圧縮（既定）、Gzip、Brotli を選べます。圧縮を選ぶと既定では PCK と Wasm（C# や GDExtension のサイドモジュールを含む）の非圧縮版を出力せず、ページが `.gz`／`.br` を直接取得します。配信サーバーで対応する `Content-Encoding` を設定してください。`Keep Uncompressed Files` を有効にすると元ファイルも残せます。エディタからの実行では元ファイルを残します。
- **C# の Web ビルド**: C# ゲームのサイドモジュール名を `libdn2cpp.wasm` に統一し、Wasm SIMD を既定で有効にしました。この版のエディタには同じ配布版の Web テンプレートを使用してください。ネイティブ向けのライブラリ名と単体 Wasm ビルドの SIMD 既定値は変わりません。
- **Web のセーブ**: `OS.GetUserDataDir()` などで取得した `user://` の実パス配下への `System.IO` の変更を、Godot が IndexedDB に自動で同期します。ブラウザのストレージが利用できる場合に限り、同期前にページを閉じると直近の変更が失われることがあります。
- **エクスポートの進捗**: Godot エディタのプログレスバーが、C# から C++ への変換、CMake の構成、コンパイル・リンク、成果物の配置に合わせて進むようになりました。
- **リフレクションのトリミング**: CLI の `--reflection-trim-level` と Godot のエクスポートプリセットに `None`／`Conservative`／`Aggressive` を追加しました。既定は Low→None、Medium→Conservative、High→Aggressive です。High と Medium は到達するメソッド本体の判定が共通で、主な差は残すリフレクション情報です。実行時にしか対象が分からない場合は、型を明示的に保持するか、トリミングを弱めてください。
- **LINQ**: 既定を NativeAOT と同じサイズ優先の経路にしました。処理速度、または従来のコールバックの実行回数やカスタム比較子での `Contains` の挙動が必要なら、`--fast-linq` を選べます（Godot では追加の変換引数に指定）。
- **C++ での定数判定**: `Dn2Cpp.Runtime.CppIntrinsics.IsKnownConstant(int)` を追加しました。直接呼び出した値を Clang／GCC 系コンパイラが定数と判断できるかを調べられ、`[ForceInlining]` と組み合わせて定数向けの処理を選べます。MSVC、CoreCLR、デリゲート経由では `false` です。
- **生成バイナリのサイズ削減**: 型情報・リフレクション情報・名前・シグネチャ・仮想呼び出し表の圧縮と共有、型や文字列の初期化、Godot のコンストラクタ登録などを見直しました。対応する ELF リンカーでは同一コードをまとめます。Android は対応 API に合わせて再配置情報を既定で圧縮し、その他の ELF ターゲットでは `DN2CPP_PACK_RELOCS` で明示的に有効化できます。
- **Android ツールチェーン**: Godot @@BASE_VER@@ に合わせて NDK r29（`29.0.14206865`）に固定しました。DeClang を使う場合も同じ NDK を使います。エクスポートの SDK／Build Tools／JDK の設定は利用ガイドを参照してください。
- **開発用の出力整理**: リポジトリの検証ツールは使い捨ての出力を各 worktree の `tmp/` に置き、ログや再試行の証跡は `artifacts/logs/` に残します。

### 主な修正

- **Web での読み込み**: 圧縮したエクスポートで、`godot.` から始まる名前の GDExtension をエンジン本体と取り違えて読み込めない問題を修正しました。エディタの Web プレビューとフォーク製ランタイムの glTF 読み込みで、小文字の16進数で URL エンコードされたファイル名を扱えない問題も修正しました。公式 Windows ゲームテンプレートのランタイムは変わりません。
- **Godot の型付きコレクション**: リフレクションを Aggressive にすると、エンジン型を要素に持つ `Godot.Collections.Array<T>` や `Dictionary<TKey, TValue>` の作成時に例外が出る問題を修正しました。必要な `NativeName` だけを保持します。
- **.NET の実行とリフレクション**: 配列を含むジェネリック型の変性判定、フレームワーク名のアセンブリにある値型の `Array.Initialize()`、構造体の `BaseType`、閉じた型を含むシグネチャの型同一性、実行時に決まるメンバー名での検索を修正しました。入れ子の `finally` を再実行したとき、以前の例外が誤って再送出される問題も修正しました。
- **ツールチェーンの更新**: ソースのみのバンドルを既存のものに上書きした際、古い事前ビルド済みランタイムを誤って再利用しないようにしました。

変更の全体は [dn2cpp のコミット差分](https://github.com/takuma-komatsu/dn2cpp/compare/d5f90352aad38d2bde42c80fff7989874e1f3188...@@DOCS_REF@@) と [Godot フォークのコミット差分](https://github.com/takuma-komatsu/godot-dn2cpp/compare/359ffc3855766658b6bc0e7b0ec6117baa61bc7b...0300379db39b4f52419cf9aa6ddb2fd1a64187dc) を参照してください。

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
