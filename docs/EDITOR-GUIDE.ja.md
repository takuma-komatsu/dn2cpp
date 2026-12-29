# dn2cpp エディタ利用ガイド

dn2cpp バックエンド入り Godot エディタのインストール、動作要件、各プラットフォームへのエクスポート手順。リリースノートに載るのはリリースごとに変わることだけで、リリース間で変わらない手順はこのファイルにあります。

- このガイドは日本語のみで、英語版はありません（原本が日本語です）。
- 内部設計は `docs/EDITOR-EXPORT-DESIGN.md`、リリースを切る手順は `docs/RELEASE.md` にあります。

<!-- リリースノートは各節をアンカーで指す。見出しに括弧・読点・句点・バッククォート・
     `**` を書くと GitHub のスラグと合わなくなり、リンクは 200 を返したままページ先頭に
     着地する。 -->

## ダウンロードファイルの検証

リリースページの **Assets** 一覧から、必要な配布ファイルと `SHA256SUMS.txt` を同じフォルダへダウンロードします。macOS では展開する前に、ダウンロードしたファイルごとに次を実行してください。

```
shasum -a 256 <ダウンロードしたファイル名>
```

Linux では次を実行します。

```
sha256sum <ダウンロードしたファイル名>
```

Windows には `shasum` がないため、PowerShell でダウンロードしたファイルごとに次を実行します。

```
Get-FileHash <ダウンロードしたファイル名> -Algorithm SHA256
```

出力されたハッシュを `SHA256SUMS.txt` の該当行と大文字小文字を無視して照合してください。


## インストール

エディタと、エクスポート先に必要なテンプレートはリリースページの **Assets** 一覧からダウンロードしてください。

### macOS エディタ

```
unzip <ダウンロードした macOS エディタの zip>
xattr -dr com.apple.quarantine Godot-dn2cpp.app
open Godot-dn2cpp.app
```

> このアプリは **ad-hoc 署名のみで、notarize されていません**。macOS はブラウザでダウンロードしたものに quarantine 属性を付け、それを持つ非 notarize アプリの起動を拒否します。上記の `xattr` コマンドはこのアプリを起動できるようにするための処置で、このアプリ 1 つの quarantine 属性のみを削除します。
>
> `spctl --master-disable` は**実行しないでください**。マシン全体で Gatekeeper を無効化してしまい、未署名のエディタを 1 つ入れることに比べてはるかに大きな変更になります。

### Windows エディタ

展開する前に、ブラウザが zip ファイルに付与したブロックを解除してください。プロパティ → 全般 → セキュリティで「許可する」を選択します。ブロックは展開後のファイルにも引き継がれます。

ダウンロードした Windows エディタの zip を展開し、`Godot-dn2cpp\Godot-dn2cpp.exe` を実行してください。普段の編集はこれで行います。

> エディタは**署名されていない**ため、起動時に SmartScreen が発行元不明の警告を表示します。表示された場合は「詳細情報」→「実行」を選択すると起動できます。署名の代わりとなるのが `SHA256SUMS.txt` であり、実行前のハッシュ照合はそのためのものです。

**Windows ゲームをエクスポートする場合も、起動方法は同じです。** ビルドに使う MSVC の環境はエディタが自分で探して取り込むため、Developer Command Prompt for VS から起動する必要はありません。必要なのは Visual Studio の C++ ワークロードが入っていることだけです（[動作要件](#動作要件)を参照）。

隣にある `Godot-dn2cpp.console.exe` はコンソールウィンドウ付きで起動します。エクスポート中のログをその場で流し見たいときの選択肢で、できることは `Godot-dn2cpp.exe` と同じです。

```
cd <展開先>\Godot-dn2cpp
Godot-dn2cpp.console.exe
```

> `Godot-dn2cpp.exe` は隣にあるもの（`GodotSharp\`、`.console.exe`、D3D12 の DLL）を必要とします。**`.exe` だけを取り出すと動作しなくなります。** 別の場所へ移動する場合はフォルダごと移動してください。

展開先の `RELEASE.txt` に、このビルドの識別情報（`release`、`fork_commit`、`engine_provenance`、`toolchain_content_hash`、`editor_version_string`）が記載されています。バグ報告は <https://github.com/takuma-komatsu/dn2cpp/issues> へ、このファイルの内容をそのまま貼り付けてください。

### Linux エディタ

ダウンロードした Linux エディタのアーカイブを展開し、`Godot-dn2cpp/Godot-dn2cpp` を実行してください。

```
tar -xzf <ダウンロードした Linux エディタの tar.gz>
./Godot-dn2cpp/Godot-dn2cpp
```

> エディタは隣にある `GodotSharp/` を使い、Linux 向けのエクスポートは `templates/` のテンプレートを使います（[Linux へのエクスポート](#linux-へのエクスポート)を参照）。別の場所へ移動する場合はフォルダごと移動してください。

展開先の `RELEASE.txt` に、このビルドの識別情報（リリース名、フォークと dn2cpp のコミット）が記載されています。バグ報告は <https://github.com/takuma-komatsu/dn2cpp/issues> へ、このファイルの内容をそのまま貼り付けてください。

## 動作要件

以下はすべて**エクスポートを実行するマシン**の要件です。エクスポートしたゲームの実行環境には、いずれも必要ありません。

### 対応ホスト

- **macOS 13.3 以降 / Apple Silicon（arm64）。** universal ビルドも x86_64 ビルドもありません。
- **Windows 10 / 11 の x86_64。** arm64 ビルドはありません。
- **Ubuntu 24.04 LTS 以降の x86_64。** arm64 ビルドはありません。アーカイブ内のバイナリが要求する glibc は 2.39 までですが、Ubuntu 以外のディストリビューションでの動作は確認していません。

### エクスポート先ごとに必要なもの

表中の ● は必要、— は不要を表します。**.NET SDK** がどのエクスポート先でも必要なのは、エクスポートがまずプロジェクトの IL をビルドするためです。このリリースのビルドと検証には .NET 11 SDK を使っています。dn2cpp が .NET ランタイムを取り除くのは*ゲーム*からであって、*エクスポートを実行するマシン*からではありません。テンプレートの入手方法は[エクスポートテンプレート](#エクスポートテンプレート)を、NDK と JDK の指定方法は[Android へのエクスポート](#android-へのエクスポート)を参照してください。

**macOS（Apple Silicon）ホスト**

| エクスポート先 | .NET SDK | Xcode Command Line Tools | Xcode（full） | Python 3.10 以降 | Android NDK・JDK | エクスポートテンプレート |
|---|:-:|:-:|:-:|:-:|:-:|---|
| macOS | ● | ● | — | — | — | 本リリース同梱 |
| iOS | ● | ● | ● | — | — | Godot 公式 |
| Web | ● | — | — | ●※ | — | 本リリース同梱 |
| Android | ● | — | — | — | ● | Godot 公式 |

※ リンク時に起動する `emcc` は Python で動きます。同梱の Emscripten SDK が Python を併せ持つのは Windows 版だけで、macOS 版は持っていません。Xcode / Command Line Tools の `/usr/bin/python3` はバージョンが古く `emcc` に拒否されるため、`brew install python` などで別途用意してください。
Node.js の列が無いのは、`emcc` がリンクのたびに起動する **Node.js** を同梱の Emscripten SDK が内側に持っているためです。
このホストから Windows および Linux へはエクスポートできません。

**Windows（x86_64）ホスト**

| エクスポート先 | .NET SDK | Visual Studio の C++ ワークロード | Android NDK・JDK | エクスポートテンプレート |
|---|:-:|:-:|:-:|---|
| Windows | ● | ●※ | — | Godot 公式 |
| Web | ● | — | — | 本リリース同梱 |
| Android | ● | — | ● | Godot 公式 |

※ ビルドは MSVC で行いますが、必要なのはインストールされていることだけです。ビルド環境はエディタが自分で探して取り込むため、特別なシェルから起動する必要はありません。下の[Windows と Visual Studio](#windows-と-visual-studio)を参照してください。
Node.js の列が無いのは、`emcc` がリンクのたびに起動する **Node.js** を同梱の Emscripten SDK が内側に持っているためです。
このホストから macOS・iOS・Linux へはエクスポートできません。

**Linux（x86_64）ホスト**

| エクスポート先 | .NET SDK | `clang++` または `g++` | Python 3.10 以降 | Android NDK・JDK | エクスポートテンプレート |
|---|:-:|:-:|:-:|:-:|---|
| Linux | ● | ● | — | — | 本リリース同梱※1 |
| Web | ● | — | ●※2 | — | 本リリース同梱 |
| Android | ● | — | — | ● | Godot 公式 |

※1 Linux エディタのアーカイブ内の `templates/linux_template.x86_64` を、プリセットの **カスタムテンプレート → リリース** に指定します（[Linux へのエクスポート](#linux-へのエクスポート)を参照）。
※2 リンク時に起動する `emcc` は Python で動きますが、Linux エディタが同梱する Emscripten SDK は Python を持っていないため、PATH 上の `python3` を使います。Ubuntu 24.04 の `python3` で要件を満たします。
Node.js の列が無いのは、`emcc` がリンクのたびに起動する **Node.js** を同梱の Emscripten SDK が内側に持っているためです。
このホストから macOS・iOS・Windows へはエクスポートできません。

### エディタに同梱されているもの

いずれもエディタが同梱しているため、別途インストールする必要はありません。

- **cmake と ninja** — マシンに入っているものより同梱のものが優先されます。
- **Emscripten SDK** — Web エクスポートのコンパイラです。別途インストールしないでください。
- **Python** — Windows 版のみ。同梱の Emscripten SDK が自前のものを持っています。

### エクスポートしたゲームに不要なもの

- **.NET ランタイム** — ゲームに同梱されず、プレイするユーザーの環境にも必要ありません。
- **VC++ 再頒布パッケージ** — ランタイムは静的 CRT でリンクされます（[Windows へのエクスポート](#windows-へのエクスポート)を参照）。

### macOS で clang++ が見つからないとき

事前チェックが `clang++` を「見つからない」と報告した場合は、まず `xcode-select --install` を実行してください。導入済みで解決しない場合は起動方法が原因です。Finder から起動した macOS エディタは最小限の `PATH` しか引き継がず、`/usr/bin` の外に置いたコンパイラを参照できません。ターミナルからエディタを起動してください。cmake と ninja はエディタが同梱しているため、この問題の対象外です。

**Web と Android へのエクスポートは、ホストの C++ コンパイラを使いません。** どちらも自前のコンパイラを持つツールチェーンでビルドするため、事前チェックも `clang++` を探しません。Finder から起動したエディタでそのままエクスポートできます。

### Windows と Visual Studio

**Visual Studio が必要なのは、Windows ゲームをエクスポートするときだけです。** Ninja を使うと cmake は `cl.exe` を選びますが、`cl.exe` はマシンの `PATH` には無く、`INCLUDE` / `LIB` / `LIBPATH` も `vcvarsall` を実行済みのシェルの中にしか存在しません。そこでエディタは、起動時ではなくエクスポート時に `vswhere` で Visual Studio を探して `vcvarsall` を実行し、その環境をビルドの子プロセスにだけ渡します。Explorer から起動した `Godot-dn2cpp.exe` でそのままエクスポートできます。すでにビルド環境が入っているシェルから起動した場合は、そのまま何もせずそれを使います。

**Web と Android へのエクスポートは Visual Studio 自体を必要としません。** どちらも MSVC ではなく、Emscripten と Android NDK でビルドするからです。ビルドを駆動する cmake と ninja もエディタが同梱しているため、Android へのエクスポートに別途用意するものは .NET SDK と NDK・JDK だけです。Web も同様に、必要なのは .NET SDK だけです。

## dn2cpp バックエンドの使い方

プロジェクト → エクスポート → プリセットを選択 → **`dotnet/export_backend`** を **`dn2cpp`** に設定し、あとは通常どおりエクスポートするだけです。上の[動作要件](#動作要件)以外に必要なものはありません。トランスパイラ、ランタイムのソース、エクスポートしたゲームがリンクする vendored ライブラリは、すべてエディタに同梱されています。

Incremental GC に対応するターゲットでは、dn2cpp を選ぶと **`dotnet/dn2cpp/incremental_gc`** が表示されます。既定は ON です。エクスポート後も、環境変数 **`DN2CPP_GC_INCREMENTAL=0|1`**、または Godot のユーザー引数 **`-- --dn2cpp-gc-incremental=0|1`** で起動ごとに上書きできます。優先順位は「起動引数 → 環境変数 → エクスポート設定」です。同じ起動引数を複数指定した場合は最後の有効値が使われ、不正な値は警告して無視されます。Web は Incremental GC に対応しないため設定が表示されず、これらの指定にかかわらず stop-the-world GC を使います。

**Runtime IL**（`dotnet/dn2cpp/runtime_il`）は既定で OFF です。信頼できるアセンブリのバイト列を `Dn2Cpp.Runtime.HotUpdate.RunIL` で実行する場合に有効にし、ゲームのプロジェクトから [同梱の Dn2Cpp.Runtime.dll を参照](../README.md#code-stripping--preservation)してください。変換処理を組み込むため、出力サイズが増えます。

プロジェクトやプリセットの **Extra Transpile Args** に `--runtime-il` がある場合も有効です。実行時に特殊化するジェネリック定義は `--retain-il` と対象名を別々の要素に指定します。この指定だけでも Runtime IL が有効になります。通常のストリッピングとリフレクション設定は変わらないため、IL から呼び出すメンバーは `[Preserve]` や `link.xml` で明示的に保持してください。[対応範囲と保持方法](BPI-FORMAT.md#in-memory-conversion)

エディタ設定 → **`dotnet/export/dn2cpp_toolchain_path`** で別のツールチェーンレイアウトを指定できます。同梱のものではなく自分でビルドした dn2cpp を使用したい場合は、ここで指定します。同様に **`dotnet/export/dn2cpp_cmake_path`** と **`dotnet/export/dn2cpp_ninja_path`** で、同梱の cmake / ninja を自前のものに差し替えられます。

## エクスポートテンプレート

下に挙げていないターゲットは、**標準の Godot .NET エクスポートテンプレート**をそのまま使います。使うのはリリース名 `<godot version>-dn2cpp.<X>.<Y>` の `<godot version>` に対応する upstream のバージョンで、通常どおりインストールしてください。

- **Web** — upstream は C# に対応した Web テンプレートを配布しておらず、また配布できないため、Web のリリース用・デバッグ用エクスポートテンプレートが必要です。
- **Linux** — Linux エディタのアーカイブに同梱の `templates/linux_template.x86_64` を、リリース用のカスタムテンプレートとして使います。詳細は下の[Linux へのエクスポート](#linux-へのエクスポート)を参照してください。
- **macOS** — フォークからビルドした arm64 のリリース用・デバッグ用テンプレートが 1 つの ZIP に入っています。配布版のエディタと同じリリースのアセットを使ってください。詳細は下の[macOS へのエクスポート](#macos-へのエクスポート)を参照してください。

## Windows へのエクスポート

リリース名の Godot バージョンに対応する公式 .NET エクスポートテンプレートを通常どおりインストールして使用します。カスタムテンプレートの指定は不要です。Visual Studio の C++ ワークロードも必要です（[動作要件](#動作要件)を参照）。エディタの起動方法は問いません。

エクスポートしたゲームは **VC++ 再頒布パッケージを必要としません**。ランタイムは静的 CRT でリンクされます。

Windows ホストからエクスポートできるのは **Windows / Android / Web** だけです。macOS と Linux へのエクスポートはエラーになります。iOS は Apple SDK の検証に失敗し、「Xcode をインストールしてください」という、Windows 上では意味を成さないメッセージが表示されます。

## macOS へのエクスポート

バックエンドはエクスポートを実行しているマシン向けにゲームをコンパイルし、クロスコンパイルはできません。そのため macOS のプリセットはアーキテクチャを**ひとつ**だけ選ぶ必要があり、それがこのエディタ自身の `arm64` です。upstream のアーカイブには `universal` のバイナリしか入っておらず、エクスポータは `godot_macos_<cfg>.<architecture>` という正確な名前でバイナリを探すため、何も見つけられません。Assets の `godot-<リリース名>-macos-arm64-template.zip` にはこの名前のバイナリが入っています。設定は 2 か所必要で、そのうち片方はエクスポートダイアログにありません:

1. プリセットの **カスタムテンプレート → リリース**と**デバッグ**の両方に、そのアーカイブそのものを指定します。この欄に指定するのはアーカイブそのものであって、その中身ではありません。1 つのアーカイブが両方を兼ねます。
2. エディタを終了してから、アーキテクチャをプリセットに手動で追記します。macOS のエクスポータは `binary_format/architecture` を保存はするものの表示しないため、ダイアログからは設定できません。`export_presets.cfg` の、macOS プリセットの `[preset.N.options]` ブロックに次を追加します:

   ```
   binary_format/architecture="arm64"
   ```

既定値の `universal` のままにすると、エクスポートはこの設定名を示すエラーで失敗します。`universal` は 2 つのアーキテクチャを選ぶ指定であり、バックエンドが対応できるのは 1 つだからです。

## Linux へのエクスポート

Linux へのエクスポートは Linux エディタで行います。バックエンドはホストの C++ コンパイラ（PATH 上の `clang++` または `g++`）でゲームをコンパイルし、クロスコンパイルはできません。そのため Linux のプリセットのアーキテクチャ（`binary_format/architecture`）は、既定値の `x86_64` のままにしてください。

プリセットの **カスタムテンプレート → リリース** に、エディタのアーカイブに同梱の `templates/linux_template.x86_64` を指定します。デバッグ用のテンプレートは同梱していないため、エクスポート時はダイアログの **Export With Debug**（デバッグ付きエクスポート）のチェックを外してください。既定ではオンになっており、そのままではデバッグ用テンプレートを探して失敗します。

## Web へのエクスポート

Web のプリセットで:

- Assets の `godot-<リリース名>-web-templates.zip` を展開します。**カスタムテンプレート（リリース）**には内側の `godot_web_release.zip`、**カスタムテンプレート（デバッグ）**には `godot_web_debug.zip` を、それぞれアーカイブのまま指定します。外側の bundle を直接指定したり、同じ内側の zip を両方の欄に指定したりしてはいけません。
- **`variant/extensions_support` = `true`** — ゲームは GDExtension ライブラリと同じ経路で side module としてロードされます。
- **`variant/thread_support` = `false`** — ゲームのライブラリは `-pthread` なしでビルドされ、Emscripten はそれをスレッド有効のメインモジュールへロードすることを拒否します。

ゲームをコンパイルするのは、エディタが同梱する **Emscripten SDK** です。これは Web エクスポートテンプレート自体をビルドしたものと同じ SDK です。同じ SDK を使うのは単に手間を省くためではなく、ゲームはそのテンプレートの side module であり、両者は例外方式と動的リンクの ABI を一致させる必要があるためです。SDK も、それが起動する Node.js も同梱されているため、別途インストールするものはありません。

ブラウザのスタックトレースで managed 関数名を調べるときは、Web プリセットの **`dotnet/dn2cpp/keep_symbols`** を有効にしてください。Web 専用で既定は OFF です。有効にすると wasm の name section を残すため成果物は大きくなりますが、ブラウザが関数 index だけでなく `型名_メソッド名_m...` 形式の関数名を表示できます。この設定は Godot の「デバッグ付きエクスポート」（`--export-debug`）とは独立しており、リリースエクスポートでも使用できます。

ゲームの初期メモリを変えるときは、Web プリセットの **`dotnet/dn2cpp/override_initial_memory`** を有効にし、表示される **`dotnet/dn2cpp/initial_memory_mb`** に MiB 単位で値を指定してください。どちらも dn2cpp バックエンドの Web プリセット専用で、値はチェックが有効なときだけ使われます。チェックが OFF（既定）のときはエクスポートした wasm に手を加えず、テンプレート自身の初期メモリのままです。有効にすると、エクスポート後にメインモジュール（`<名前>.wasm`）の memory section の初期サイズだけを書き換えます。指定できる範囲はテンプレート自身の初期サイズから最大サイズまでで、範囲外の値や、メモリを import するテンプレートではエクスポートがエラーになります。最大サイズは変えないため、実行中のメモリ拡張はこれまでどおり動作します。

このプラットフォームには、他のターゲットには無い固有の制約があります:

- **スレッドがありません。** `Task.Run`、`Thread`、`Timer` は例外を投げます。
- **HTTP トランスポートがありません。** ブラウザには TCP ソケット層が無いため、`HttpClient` はリンクは通りますが、すべての呼び出しがプラットフォーム名を含む `HttpRequestException` で失敗します。
- **セーブ先には `OS.GetUserDataDir()` または `ProjectSettings.GlobalizePath("user://")` 配下のパスを使います。** このディレクトリで `System.IO` を使ってファイルやディレクトリを変更すると、Godot が IndexedDB に自動で同期します。同期は非同期なので、`FileStream.Flush(true)` やファイルを閉じた直後に再読み込みすると、最後の変更が失われることがあります。ブラウザでストレージが無効な場合や、一時ディレクトリに書いた場合は、内容はページの終了時に失われます。
- **`System.IO` は `res://` を読めません**（これはここに限らず、どのプラットフォームでも同じです）。`ProjectSettings.GlobalizePath(...)` で変換するか、パックされたアーカイブを読めるエンジン側（`FileAccess`、`ResourceLoader`）経由で読んでください。
- **時計は動きますが、分解能はブラウザのものです。** `Stopwatch` と `Environment.TickCount64` は他のターゲットと同じく単調に進みます。Web では `Stopwatch.Frequency` は 1,000,000,000 です — 単位は ticks/sec なので、1 tick = 1 ns という意味になります（デスクトップも同じとは限りません。Windows では QueryPerformanceCounter の周波数が返ります）。ただし**この値は分解能の保証ではありません**。実際に観測できる粒度はブラウザが時刻 API に課す丸めで決まり、報告値よりずっと粗くなります。フレーム時間そのものを測るなら `Godot.Time` 系のほうが素直です。
- **BCL のどこかが未対応だった場合、その症状はブラウザコンソールの `TypeError: resolved is not a function` です。** ゲームは side module としてロードされ、そこでは未解決のシンボルがリンクエラーではなく import になるため、書き出しもロードも成功し、**その関数を最初に呼んだ瞬間に**シンボル名を伴わないこのエラーだけが出ます。書き出しログには何も出ません。自分のコードの問題ではなくこちら側の穴なので、その行で何を呼んでいたかを添えて報告してください。

## Android へのエクスポート

Godot 公式の Android エクスポートテンプレートと、
[Godot 4.7.2-stable の設定](https://github.com/godotengine/godot/blob/4.7.2-stable/platform/android/java/app/config.gradle)
に合わせた Android ツールを用意します。

- **Android SDK** — エディタ設定 `export/android/android_sdk_path` に SDK の場所を指定します。Godot の SDK 設定は Android API 36、Build Tools 36.1.0 です。公式テンプレートから直接 APK を作る場合、Godot が別の署名ツールを選ばないよう、Build Tools がこの版だけの SDK を指定してください。
- **NDK** — `29.0.14206865` を SDK Manager でインストールします。既定で SDK 配下の `ndk/29.0.14206865` を使用します。`ANDROID_NDK_ROOT` または `ANDROID_NDK_HOME` を明示する場合も同じバージョンが必要です。DeClang を有効にしても NDK は変わりません。
- **JDK** — OpenJDK 17 をエディタ設定 `export/android/java_sdk_path` に指定します。`PATH` の `java` では代用できません。

## トラブルシューティング

**エクスポートに失敗すると、エディタは失敗として報告します。** ヘッドレス実行（`--headless --export-release`）の終了コードも 0 以外になり、ログには `ERROR: Project export for preset "..." failed.` が出ます。ただし成果物の有無は判定に使えません — 失敗しても、それらしいファイルが残ることがあります。原因はログで確認してください。

ログは `<プロジェクトの出力パス>/dn2cpp/logs/export-<timestamp>.log` に、最新 20 世代が保存されます。

事前チェックが次の行を出力した場合は、この行に続けて不足しているツールの名前と、その導入方法が示されます。[動作要件](#動作要件)を確認してください。

```
The dn2cpp export backend is missing tools it cannot build without:
```

Windows でこのメッセージが出る場合は、Visual Studio の C++ ワークロードが入っていないか、エディタの探索が届かない場所にインストールされています。後者であれば、ビルド環境をロード済みのシェル（Developer Command Prompt for VS）からエディタを起動すれば、それがそのまま使われます。

## 既知の制限

- macOS エディタは **notarize されておらず**（上の[インストール](#インストール)を参照）、**arm64 のみ**です。エクスポートされる macOS ゲームも同様で、universal ビルドも Intel ビルドも無く、クロスコンパイルもできません。
- Windows エディタは **x86_64 のみ**で**未署名**です。arm64 ビルドはありません。
- **Windows ゲームのエクスポートには MSVC が必要**なため、その場合のみ Visual Studio の C++ ワークロードが要ります。Web と Android へのエクスポートは対象外です（[動作要件](#動作要件)を参照）。
- Linux エディタは **x86_64 のみ**で、**Ubuntu 24.04 LTS** を最低対応とします。同梱する Linux 向けエクスポートテンプレートはリリース用だけで、デバッグ用はありません（上の[インストール](#インストール)を参照）。
- 同梱の prebuilt ランタイムキャッシュは、パッケージしたホストのツールチェーンをキーにしています。clang や NDK が異なるマシンでは、そのターゲットへの初回エクスポート時にランタイムをソースからビルドします（一度だけ遅くなりますが、結果はバイト単位で同一です）。Web 軸だけは例外です。そのツールチェーンはバンドルに同梱されているため、どのマシンでも同じキーになります。

## ライセンス

Godot は MIT で、dn2cpp バックエンドも MIT です。エディタが同梱するツールチェーンには、エクスポートしたゲームがリンクする vendored な C ライブラリが加わり、それぞれ `third_party/` 以下に自身の条項があります。

エディタは Emscripten SDK も同梱しています。upstream の Emscripten（MIT / University of Illinois NCSA）、その下の LLVM（LLVM 例外付き Apache-2.0）および Binaryen（Apache-2.0）、エクスポートした Web ゲームがリンクする wasm ランタイムライブラリ（libc++、libc++abi、libunwind、compiler-rt、および musl 由来の libc）、それにリンク時に `emcc` が読み込む npm パッケージ群です。同梱したバイナリに対応するライセンス文書は、LLVM と Binaryen のものも含めてすべて `emsdk/LICENSES/` 以下にまとめてあります — 両者は upstream のアーカイブ自体がライセンス文書を含んでいないため、ビルド元のリビジョンから取得した原文を dn2cpp 側で同梱しています。
