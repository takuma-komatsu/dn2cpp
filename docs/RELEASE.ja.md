# RELEASE — godot-dn2cpp エディタのリリース手順

原本は英語版 `docs/RELEASE.md`。食い違ったら英語版が正しい。

macOS でドラフトを作り、Ubuntu で Linux エディタを作成し、Windows で全 5 レーンを検証してから公開する。

同じ手順を 1 コマンドずつの形でまとめるなら、事前条件が揃った後に

```bash
cd <DEV>
./dist/release-run.sh macos   --version "$V" --prev-version "$PREV" [--repo "$REPO"] [--out "$OUT"]
./dist/release-run.sh linux   --version "$V" --prev-version "$PREV" [--repo "$REPO"] [--out "$OUT"]
./dist/release-run.sh windows --version "$V" --prev-version "$PREV" --linux-out "$LINUX_OUT" [--repo "$REPO"] [--out "$OUT"]
```

`--dry-run-only` でも setup・build・package と `release-github --dry-run` までは
通常どおり実行するが、リモートのリリースは変更しない。macOS では draft 作成と
handoff upload、Windows では handoff removal と publish をスキップする。
macOS レーンだけを検証する場合は単独で実行する:

```bash
./dist/release-run.sh macos --version "$V" --prev-version "$PREV" --dry-run-only
```

Ubuntu 版と Windows 版は macOS の通常フローが作成した draft と handoff が前提で、Ubuntu 版は Windows が handoff を落とす前に走らせる。Ubuntu 24.04 x86_64 で macOS がパッケージした `dn2cpp_commit` と `fork_commit`（どちらも `editor-macos.metadata` にある）をチェックアウトし、上記の Linux 版を実行する。どちらかのツリーが別のコミットにあれば拒否される。出力の `editor-linux.metadata` と `Godot-$V-linux-x86_64.tar.gz` を Windows ホストの 1 つのディレクトリに移し、そのディレクトリを `--linux-out` に指定する。Linux 版はアップロードも公開もしない。Windows 版はこの 2 ファイルを取り込み、共有の `SHA256SUMS.txt` にその行を足してから以下の検査を走らせる。手作業での同じ手順がフェーズ L と C-3b。

Ubuntu 24.04 のマシンが無ければ、GitHub Actions の **Package Ubuntu editor** を `version` と、`editor-macos.metadata` から写した `dn2cpp_commit` と `fork_commit` を指定して実行する。GitHub はワークフローとその入力を実行時に選んだブランチから読むので、`main` から実行する。ワークフローはその dn2cpp コミットを自分でチェックアウトするので、`main` がそのコミットより進んでいてよい。2 ファイルは Actions アーティファクトに保存され、何も公開しない。ダウンロードしたディレクトリを `--linux-out` に指定する。ローカルビルドには [Godot の Linux ビルド依存](https://docs.godotengine.org/en/stable/engine_details/development/compiling/compiling_for_linuxbsd.html) が要る。

公開なしで検証する場合:

```bash
./dist/release-run.sh windows --version "$V" --prev-version "$PREV" --linux-out "$LINUX_OUT" --dry-run-only
```

handoff を残すため、Windows の dry-only 版は `release-github` に `--publish` を
渡さない。このため C-5 の publish 専用検査である「アクティブレーン外のアセットが
無いこと」は検査しない。通常フローでは handoff を落とした後の dry-run で検査する。

`release-run` はこの文書の順序をそのまま反映したラッパーです。まずは Phase 0 の
前提を満たしておくこと。

**この文書は手順書であり、設計の説明ではない。**なぜこの形なのかは
`docs/EDITOR-EXPORT-DESIGN.md` §11 にある。ここでは繰り返さない。

---

## 0. 最初に読むチェックリスト

### 必要なホスト

| ホスト | 担当レーン | 必須 |
|---|---|---|
| macOS（Apple Silicon） | `editor-macos` / `web` / `macos` | Xcode Command Line Tools、Xcode（iOS 軸）、Android NDK 29.0.14206865、本物の python3（Xcode 同梱のスタブは不可）、`gh`（認証済み） |
| Ubuntu 24.04 LTS（x86_64） | `editor-linux` | Godot の Linux ビルド依存、Clang、CMake と Ninja、macOS と同じ .NET SDK、Python 3 と SCons、binutils、`gh`（認証済み） |
| Windows（x86_64） | `editor-windows` | Visual Studio の C++ ワークロード、Android NDK 29.0.14206865、ホストの Python 3、`gh`（認証済み） |

- **順序は固定**（macOS → Ubuntu → Windows）。新規または draft のリリースでは、
  `dist/release-github.sh --publish` に全 5 レーンが必要。公開済みのリリースは
  公開時のレーンのまま —— それより少なく名指すと、どのレーンも宣言しない
  アセットが載っていることになり、`--publish` が拒否する。
- **シェルは普段のもので構わない**（macOS は zsh のままで通る）。Windows だけは
  Git Bash / MSYS が前提。macOS で python3 の版が問われるのは Web エクスポート
  ゲート（`gates/build-and-run-godot-editor-export-web.sh` ほか）の中だけで、
  Homebrew などの本物の python3 が PATH の先頭にあれば発火しない。

### 事前に決めること

**バージョン番号。** 形式は `<godot のバージョン>-dn2cpp.<X>.<Y>` 以外を
受け付けない。判定は `gates/_godot_release.sh` の `release_version_split` 1 つで、
`dist/release-github.sh`、`dist/package-editor-macos.sh`、
`dist/package-editor-windows.sh`、`dist/package-macos-template.sh`、
`dist/package-web-template.sh` がそこを通る。
エディタパッケージャはさらに、
`<godot のバージョン>` がフォークの `version.py` と一致することを要求する。

`<X>.<Y>` は dn2cpp 自身の semver で、何が動いたかで採番する:

- フォーク（エディタ）が更新された → `X+1`、`Y=0`
- dn2cpp だけが更新された → `Y+1`

旧形式 `<godot のバージョン>-dn2cpp.<n>` で公開済みのリリースはそのまま残るが、
スクリプトが受け付けるのは新形式だけ。

以降のコマンドは、各ホストでこの変数を置いてから実行する:

```bash
V=<godot のバージョン>-dn2cpp.<X>.<Y>      # 例: 4.7.2-dn2cpp.18.0 の形
PREV=<1 つ前のリリース>                # ノートの見出しに出る。旧形式でもよい
REPO=takuma-komatsu/godot-dn2cpp      # --repo の既定値。変えるなら全ホストで揃える
```

**各系列は独立してリリースする。** `--version` で次の組み合わせを選ぶ。
Experimental は GitHub 上の区分で、エンジン自体は stable。

| タグ先頭・SDK | エンジン | フォークの公開ブランチ | GitHub | 既定の出力先 |
|---|---|---|---|---|
| 4.7.2 | 4.7.2 | `dn2cpp/main` | Latest | `artifacts/release` |
| 4.8.0 | 4.8 | `dn2cpp/4.8-experimental` | Pre-release（Latest を更新しない） | `artifacts/release-4.8` |

4.8 系は公開ブランチを先に用意する。PR の HEAD は配布元にしない。
以降の手動手順では `artifacts/release` を選んだ系列の出力先に読み替え、
セットアップ前に下記を設定する。既定のフォークキャッシュも 4.8 系は `-4.8`
付きで別になる。上書きする場合も系列間で共有しない。
全ホストで macOS が記録した同じ両リポジトリの SHA を使う。
Ubuntu の手動ディスパッチには `version` と完全な `fork_commit`、
`dn2cpp_commit` を渡す。旧検証用のバイナリは流用しない。

```bash
export DN2CPP_GODOT_FORK_VERSION="${V%%-dn2cpp.*}"
case "$DN2CPP_GODOT_FORK_VERSION" in
  4.7.2) FORK_BRANCH=dn2cpp/main ;;
  4.8.0) FORK_BRANCH=dn2cpp/4.8-experimental ;;
esac
```

公開前に両版を `<インストール先>/<V>/` 以下に分けて展開する。同じアプリ名・ID
なので名前で起動せず、実行ファイルの絶対パス（macOS は
`<インストール先>/<V>/Godot-dn2cpp.app/Contents/MacOS/Godot`）を使う。
同一ユーザーで 4.7.2 → 4.8.0 → 4.7.2 と切り替え、それぞれ対応する SDK
（サンプルは net8.0 / net10.0）と同一リリースのテンプレートを選び、出力先を
分けてデスクトップと Web の C# エクスポートを起動し `DN2CPP_EXPORT_DONE` を確認する。

`artifacts/toolchain/dn2cpp-toolchain-<n>-…` の `<n>` はツールチェーンバンドルの
レイアウト版であって、リリースバージョンではない。

Windows で `EditorExportSample` を使う場合は、デスクトップゲート（gates/build-and-run-godot-editor-export.sh）と同じ
テスト依存 DLL・インポートライブラリ・プリセットを使い、書き出した EXE の
隣に DLL があることを確認する。ゲーム EXE は Git Bash から直接起動し、
Godot のログだけでなく標準出力の `DN2CPP_EXPORT_DEPENDENCY value=True` と
`DN2CPP_EXPORT_DONE` を確認する。Web はネイティブ DLL の設定を流用しない。

### 所要時間の目安

macOS（Apple Silicon）で、**セットアップ済み・ビルドキャッシュが効いた状態**を
実測した値。まっさらな状態からは未実測で、桁が変わる。特に **エンジン C++ に
差分があって `gates/setup-godot-fork.sh` が scons ビルドに入ると、そこだけで
別途 1〜2 時間**。

| 段階 | 所要時間 |
|---|---|
| `gates/setup-buildtools.sh` / `gates/setup-emsdk.sh` | 各 1 秒未満（どちらもスキップ） |
| `gates/selfhost-emit.sh` | 約 13 分（スタンプ一致なら即） |
| `gates/setup-godot-fork.sh` | 約 2.5 分（engine hash 一致でエディタとテンプレートはスキップ、ツールチェーンバンドルと managed assemblies のみ再実行） |
| `dist/package-web-template.sh` | 1 秒未満 |
| `dist/package-macos-template.sh` | 約 10 秒 |
| `dist/package-editor-macos.sh`（smoke 込み） | 約 6.5 分 |
| `dist/smoke-test.sh` | 約 1 分 |
| `dist/release-github.sh --dry-run` | 約 10 秒 |

**各ホストを同じ日に走らせる必要はないが、その間に両リポジトリの `main` /
選択したフォークブランチを進めてはいけない**（§0-C）。

---

## フェーズ 0: 事前確認（全ホスト共通）

### 0-A. 両リポジトリの状態

macOS で新しいリリースの `V` と `PREV` を決めたら、`origin/main` の先端と一致する
クリーンな dn2cpp の `main` で、`dist/release-notes-template.md` の今回の変更点の
箇条書きと比較 URL を更新する。`PREV` とフォークの比較 URL は系列ごとに選び、
初回の Experimental では比較の基準にした版を明記する。
直接 push の権限を持つリリース担当者が、その差分だけを
`main` にコミットし、`git push origin main` を実行する。この push に PR 作成・PR の CI 待ち・
pre-merge の実行は不要。ガイドの編集やテンプレートの形式変更などは通常の PR 手順で取り込む。

`dist/release-github.sh` は、リモートに無いコミットを名指すリリースを拒否する。
**push はこの手順の前提であって、スクリプトはやってくれない。**

```bash
# フォーク（godot-dn2cpp）
git -C <FORK> fetch --tags --prune --prune-tags --force origin
git -C <FORK> checkout "$FORK_BRANCH"
git -C <FORK> status --porcelain --untracked-files=no    # → 空であること
git -C <FORK> rev-parse HEAD                             # ← 控える（全ホストで一致必須）
git -C <FORK> merge-base --is-ancestor HEAD "origin/$FORK_BRANCH" && echo pushed

# dn2cpp — macOS は main、他のホストは macOS が使ったコミット（下記）
git -C <DEV> fetch origin
git -C <DEV> checkout main
git -C <DEV> status --porcelain --untracked-files=all    # → 空であること
git -C <DEV> rev-parse HEAD                              # ← 控える
git -C <DEV> merge-base --is-ancestor HEAD origin/main && echo pushed
```

- フォークの追跡ファイルに未コミット変更があると die する（`bin/` などの
  untracked は対象外）。
- **dn2cpp 側は untracked も対象**。ツールチェーン束はワーキングツリーから
  作られるので、`src/` に落ちている野良 `.cs` もそのまま束に入る。既定に頼らず
  `--untracked-files=all` と書くこと —— 自分の git 設定に
  `status.showUntrackedFiles=no` があると、まさにそのツリーを「clean」と
  答えてしまう。パッケージャ側が明示しているのも同じ理由。
- `dn2cpp` 側で確認するリモートは **`origin`（公開リポジトリ）**。`archive`
  にしか無いコミットは、ノートがリンクする先から辿れないので die する。
- タグが古いコミットを指したまま残っていると die する。消してから fetch し直す:
  `git -C <FORK> tag -d $V && git -C <FORK> fetch --tags origin`

### 0-B. ゲートが green か

リリースはゲートを走らせない。`dist/package-editor-*.sh` の smoke が
エディタエクスポートのゲート（Linux はデスクトップの 1 本だけ）を流す。
組み立て済みのツールチェーンを使い、作り直したり再配置したりせず、エクスポートの
前後で同じ内容であることを検証する。
**パッケージング前に、リリースノートを含む dn2cpp のリリース対象コミットで
`gates/pre-merge.sh` が成功したことを確認する。**

例外はリリーススクリプト自身の拒否で、こちらは通常のスイート内の
`gates/build-and-run-release-preconditions.sh` が実行している —— 合成 metadata で
各拒否を発火させ、終了コードだけでなく remedy の文言まで照合する。つまり
スイートが green なら、本ファイル末尾の表にある文言は実際に出てくるものと同じ。

Mac・Windows（Git Bash）では、同じシェルとユーザープロファイルで
セットアップ後、セルフホストや Godot のビルド前に
§A-1 / §C-1 のホスト事前確認を行う。ローカルゲートで公式 .NET の
検証用環境も使う場合は、事前確認に `--with-gate-fixture` を付ける。

### 0-C. 全ホストが同じコミットにいること

- **フォークのコミット**は `dist/release-github.sh` が強制する。全エディタの
  `fork_commit` が一致し、かつタグを張るコミットと一致していなければ die。
- **`engine_provenance` / `base_pin` / `corelib_framework`** も全レーン一致を
  強制される（`.NET SDK` のバージョン違いは `corelib_framework` で落ちる）。
- **dn2cpp のコミットも強制される**（両端で）。エディタのパッケージャは
  `--dn2cpp-commit` を必須で取り、ツリーがそのコミット **そのもの** で、かつ
  clean でなければ拒否する —— 束はワーキングツリーから作られるので、`HEAD` を
  読むだけのスタンプは作られてもいないものを名指してしまう。その上で
  `dist/release-github.sh` が `engine_provenance` と同じ機構でレーン間の一致を
  要求する。だから **Ubuntu と Windows は `main` の先端では
  なく、macOS が使ったコミットをチェックアウトする**:

  ```bash
  git -C <DEV> checkout "$(sed -n 's/^dn2cpp_commit=//p' artifacts/release/editor-macos.metadata)"
  ```

  引き渡された metadata がその値の唯一の出所。**`main` を追うと 2 つの経路で
  壊れる** —— macOS がレーンを切ったあとに `main` が進んでいれば
  レーン間の不一致で die し、その進んだ分がまだ push されて
  いなければ「`origin/main` に含まれない」で die する。
- **リリースノートは、最後に走ったホストの `dist/release-notes-template.md`
  で全文が再レンダリングされる。**しかもノートは `docs/EDITOR-GUIDE.ja.md` を
  *そのホストの* dn2cpp `HEAD` で固定してリンクする。どちらかがホスト間で
  違えば、後から走ったホストの版が読者の見るものになる。これがホスト間で
  コミットを揃える実務上の最大の理由。

### 0-D. 前回リリースの資産を退避する

`dist/release-github.sh` は `SHA256SUMS.txt` の**行集合とアクティブレーンの
アセット集合が両方向で一致する**ことを要求する。一方、各パッケージャは
`SHA256SUMS.txt` の**自分の行しか**差し替えない。前回の資産を残したまま新
バージョンをビルドすると、旧 3 行 + 新 3 行の 6 行になって
`rows for no active lane` で die する。

```bash
mv artifacts/release artifacts/release-<旧バージョン>
```

現行のレーン表に無い旧世代の metadata（例: 昔の `editor.metadata`）も、これで
同時に消える。**`--out` の中身を選んで消すのではなく、ディレクトリごと退避すること。**

### 0-E. dn2cpp だけが更新されたリリース

フォークがまったく動いていないことがある — 同じエディタの中身のトランスパイラ
だけが新しいリリースだ。**それでも全レーン・全ホストを回す。**理由は 2 つ:

- バージョンはすべてのアセット名の一部なので、前リリースのファイルは流用でき
  ない（§A-5）。
- `dist/release-github.sh` は `SHA256SUMS.txt` の行集合とアクティブレーンの
  アセット集合を両方向で突き合わせ、各レーンの metadata の `release_version`
  が今回のバージョンであることを要求する。

打つコマンドは同じで、中身が勝手に省かれるもの:

- `gates/setup-godot-fork.sh` は engine hash が一致すれば pristine clone の
  ビルド済みエディタとテンプレートを再利用する。scons ビルドは走らない
  （§A-3）。
- `gates/setup-godot-fork-web.sh` は実質 no-op（§A-4）。
- フォークへの push。動いていないので §0-A は既に満たされている。
- 新しいのはタグだけ。前リリースのタグが指すのと同じフォークコミットに、並んで
  載る。`dist/release-github.sh` が同名タグを拒むのは origin がそれを*別の*
  コミットに持っているときだけなので、これは通る。`--commit` は要らない。

省けないもの:

| 段階 | 理由 |
|---|---|
| `gates/selfhost-emit.sh` の再ベイク | `src/` が動いた — それがこのリリースの定義そのもの |
| テンプレート 2 レーンの再パッケージ | 名前と `release_version` のため。中身は前バージョンとバイト一致でありうる |
| エディタ全レーンの再パッケージ（smoke 込み） | 変わったのはトランスパイラ本体なので、smoke *こそ*リリースの中身 |
| `artifacts/release` の退避（§0-D） | 他のリリースと同じ |
| `dist/release-notes-template.md` の手書き更新 | `--prev-version` が束縛するのは見出しのバージョンだけ。箇条書き本文と compare URL は手書きのままで、古くなっても何も検出しない（*リリースノート*） |
| 引き渡し（§B） | Windows エディタも他と同じ 1 レーン |

所要時間は*所要時間の目安*の表のとおり。

逆に、フォークが動いたリリースでは `X+1`、`Y=0` に採番し（*事前に決めること*）、
上の「省かれるもの」は成立しない — engine hash が動いており、scons ビルドが
走りうる。

---

## フェーズ A: macOS ホスト

### A-1. セットアップ 2 本（**必ず既定の `--out` で**）

```bash
cd <DEV>
./gates/setup-buildtools.sh      # 先に。理由は下
./gates/setup-emsdk.sh
./dist/release-preflight.sh "$V"
```

- **`--out` を指定しないこと。** 既定の出力先は、後段の解決関数
  （`dn2cpp_emsdk_resolve` と `dist/package-toolchain.sh` の buildtools 解決）が
  ピンのバージョンとホストタグから組み立てるパスと同一。別の場所に置くと、
  バンドルに何も同梱されないまま静かに進む。
- **`setup-buildtools.sh` は `setup-godot-fork.sh` より先。**
  cmake/ninja 無しでのパッケージングは警告どまりで成功するが、
  `dist/package-editor-macos.sh` は size report の `buildtools` 行が無いと die する。
  同じ理由で `emsdk` 行と `emsdk/node` 行も必須。
- どちらも冪等。ピンの sha256 を検証してから展開するので、途中で切れた
  ダウンロードが完全なアーカイブとして読まれることはない。

macOS では Emscripten が選ぶ Python 3.10 以降を PATH の先頭に置く。
DN2CPP_PYTHON だけでは Emscripten の Python は切り替わらない。

### A-2. self-host CLI

ビルドし直しが要るかは、ソースの最終コミット日時と既存バイナリの mtime を並べれば
判断できる:

```bash
git log -1 --format=%ci -- src runtime third_party
ls -l artifacts/selfhost-fullcli/dn2cpp
```

ソースの方が新しければビルドし直す。

```bash
./gates/selfhost-emit.sh
cat artifacts/selfhost-fullcli/dn2cpp.src-hash
```

`dist/package-editor-macos.sh` は、このスタンプが `src/` `runtime/`
`third_party/` の現在のハッシュと一致しない限り die する。

**`dist/package-toolchain.sh` の自動での再ビルドを当てにしないこと。** stale を
検出すると自分で `gates/selfhost-emit.sh` を呼ぶが、**それが失敗しても warning
を出して続行し、古いバイナリをそのまま詰める**。手で先に走らせて成功を見るのが
正しい。

### A-3. フォークのキャッシュとツールチェーンバンドル

```bash
mkdir -p artifacts/logs
./gates/setup-godot-fork.sh --macos-template-debug 2>&1 | tee artifacts/logs/setup-godot-fork.log
```

リリースホストの `--macos-template-debug` は、Release と同じエンジン
キャッシュを使ってフォークの arm64 Debug 実行ファイルも準備する。通常の
pre-merge で使うのは Release のみ。エンジン C++ に差分があり、キャッシュが
なければ SCons でビルドする。

ログの `engine hash:` を控える。**ホスト間でこの値が一致しないと、
`engine_provenance` の照合で必ず die する**（1 リリース = 1 エンジンのソース）。

このログには MSBuild の出力がホストのロケールで混ざる。**ログを機械判定に
使うなら英語を前提にしないこと。**

### A-4. Web テンプレートのペアをビルドする

```bash
./gates/setup-godot-fork-web.sh 2>&1 | tee artifacts/logs/setup-godot-fork-web.log
```

- engine hash が動いていなければ、ここは実質スキップになる。フォークの差分が
  managed 側だけなら再ビルドは起きず、**各構成の zip は前バージョンの同じ構成と
  バイト一致になりうる**。それでも A-5 の `dist/package-web-template.sh` は必ず走らせる ——
  アセット名にバージョンが入り、`web.metadata` の `release_version` は全レーン
  一致検査の対象だから、前バージョンのファイルを流用することはできない。
- setup は stock の artifact root に `template_release` と `template_debug` を作る。
  両方が fresh で、emcc と provenance が一致し、バイト列が異なることを確認する。
- `CRI=1` を付けないこと。CRI のペアは第三者 SDK を含む variant で、
  リリースアセットにしてはならない（`dist/package-web-template.sh` が
  flavor を検査して落とす）。

### A-5. アセットをビルドする（**web → macos → editor の順で**）

```bash
./dist/package-web-template.sh   --version "$V"
./dist/package-macos-template.sh --version "$V"
./dist/package-editor-macos.sh   --version "$V" --dn2cpp-commit "$(git rev-parse HEAD)" \
    2>&1 | tee artifacts/logs/pkg-editor-macos.log
```

- **`--dn2cpp-commit` は、全エディタを切る元のコミットをこのホストが名指す
  ためのもの。**必須で、ツリーがそのコミットでない場合も、未コミットの作業が
  ある場合も拒否される（コンパイラが読む以上、untracked も含む）。Ubuntu と
  Windows はこの値をこのレーンの metadata から取る（§L-2、§C-3）。

- **順序は強制。** `dist/package-editor-macos.sh` の smoke は、
  `<out>/godot-$V-web-templates.zip` とその `.provenance` を
  **リリース資産として**読み、正確な `godot_web_release.zip` /
  `godot_web_debug.zip` のペアを展開して両方でエクスポートする。無ければ「先に Web
  テンプレートを切れ」というメッセージを出して die する。同梱 SDK の `emcc_version` が
  `web.metadata` と一致することも要求する。食い違ったら順に:
  `FORCE=1 ./gates/setup-godot-fork-web.sh` → `./dist/package-web-template.sh --version "$V"`。
- **macOS テンプレートも毎リリース作成する。** フォークのエンジンの由来を
  照合した arm64 の Release／Debug 実行ファイルを、フォークの
  `macos_template.app` のリソースと一緒に 1 つの ZIP に入れる。アーキテクチャ、
  ビルド構成、署名を両方検証し、エディタの smoke にはこの ZIP の Release を使う。
  このアセットに upstream の `macos.zip` は使わない。以前の upstream 由来の
  macOS アーカイブを配布したリリースのノートを再生成する場合は、そのリリースの
  dn2cpp コミットとメタデータを使用する。
- `dist/package-editor-macos.sh` は既定で `--smoke` が付く
  （`gates/build-and-run-godot-editor-export.sh` と
  `gates/build-and-run-godot-editor-export-web.sh` を、組み立てた `.app` 自身に
  対して実走させる）。切らないこと。
  署名済み ZIP の展開先でも、同梱 SDK で WebAssembly をリンク・実行し、
  SDK の内容とアプリの署名が変わらないことを確認する。
- prebuilt 軸が 1 つでも欠けると die する。macOS の必須集合は
  `host` + iOS 3 軸 + `android-arm64-v8a` + `web-wasm32`。
  `--allow-partial-prebuilt` で降格を受け入れられるが、**ノートの
  `prebuilt_axes` 行が劣化する**ので、まず欠けている前提（Xcode / NDK / emsdk）を
  入れること。`host` 軸が欠けている場合だけは、このフラグを付けても die する。

Web エクスポートの smoke は、終了時に必ず `Terminated: 15 ... http.server` を
出す。**後片付けの SIGTERM であって失敗ではない。**

出力（`artifacts/release/`）:

```
Godot-$V-macos-arm64.zip                 + editor-macos.metadata
godot-$V-web-templates.zip{,.provenance} + web.metadata
godot-$V-macos-arm64-template.zip        + macos.metadata
SHA256SUMS.txt                           ← この時点で 3 行
```

Web の outer zip に入るのは `godot_web_release.zip` と
`godot_web_debug.zip` だけ。`web.metadata` は `flavor=stock` を必須とし、
両 inner の名前と SHA-256 を `release_template*` / `debug_template*` として
記録する。名前も hash も同じであってはならない。outer zip は 1 レーンの
1 アセットなので、checksum の行は引き続き 1 行だけ。

### A-6. dry-run

```bash
./dist/release-github.sh --version "$V" --prev-version "$PREV" --dry-run
```

`--lane` を 1 つも渡さないときの既定が、ちょうど macOS ホストの 3 レーン
（`editor-macos` `web` `macos`）。read-only で全プリコンディションを実走し、
ノートをレンダリングし、実行するはずだった git / gh コマンドを印字して終わる。

**`--dry-run` でもノート本文は実際に書き出される。**誰の目にも触れる前に本文を
読み、`docs/EDITOR-GUIDE.ja.md` への固定リンク 2 本（ガイド本体とダウンロード
ファイルの検証節）を辿るのはここ。

**認識が食い違ったら議論せずこれを回す。** 落ちた行がそのまま原因。

### A-7. draft を作る

```bash
./dist/release-github.sh --version "$V" --prev-version "$PREV" 2>&1 | tee artifacts/logs/release-macos.log
```

- **`--publish` を付けない。** draft のまま Windows に渡す。draft は
  「アセットが途中までしか載っていない状態が誰にも見えない」唯一の状態。
- **`SHA256SUMS.txt` を 3 行のまま置く。** Windows や Linux のエディタの行を
  先回りして足すと、行集合とアクティブレーンの照合で die する
  （"rows for no active lane"）。Windows エディタの行はそのパッケージャが自分で
  足し、Linux の行は C-3b で足す。
- タグはここで作られて push される。以後の再実行では「既に origin にある」と
  報告してタグには触らない。
- **次に引き渡し用の tarball をこの draft に載せる**（§B）。載っている間
  `--publish` は拒否するので、Windows ホストで落とす（C-4）。

---

## フェーズ B: 引き渡し

Windows ホストへ渡すのは、`artifacts/release/` の **6 ファイル**と、フォーク
ルートの **`web_emcc.txt`** と **`web_emcc_debug.txt`** の計 8 点。draft リリースに
1 つの tarball `internal-handoff-$V-macos-to-windows.tgz` として添付して運ぶ。
点数は検査される —— `get` はアーカイブのメンバ一覧がちょうどこの 8 点であることを要求する。
Ubuntu も同じ `get` を走らせ（L-1）、`editor-macos.metadata` の 2 つのコミットだけを
読む。

| 渡すもの | なぜ |
|---|---|
| `editor-macos.metadata` `web.metadata` `macos.metadata` | `--uploaded-lane` はメタデータを**ローカルの `<out>/<lane>.metadata` から読む**。全スキーマを引き続き必須とし、公開 Provenance は draft 本文と照合し、該当する整合性・レーン間一致検査も維持するので、手で書き直してはいけない |
| `SHA256SUMS.txt`（3 行） | Windows エディタのパッケージャ（C-3）と Linux の取り込み（C-3b）がそれぞれ 1 行を追記する。全 5 行を最終的なアセット集合と照合する |
| `godot-$V-web-templates.zip` | 実体が要る。Windows エディタの smoke が展開し、異なる Release / Debug の内側テンプレートで 1 回ずつエクスポートするため |
| `godot-$V-web-templates.zip.provenance` | 同 smoke がペアのエンジン provenance を読む。無い場合は `web.metadata` から導出されるが、その場合ハッシュ一致が必須 |
| フォークルートの `web_emcc.txt` | `dist/package-editor-windows.sh` の smoke が smoke-root へコピーする必須ファイルの 1 つで、無ければ `the fork root has no web_emcc.txt` で die する。**書くのは `gates/setup-godot-fork-web.sh` だけ**で、Windows はそれを走らせない（C-1）ので macOS 側のものを置くしかない |

`web_emcc.txt` の**中身**は emcc の版文字列で、Web エクスポートゲートの
キャッシュキーに入るだけ。emcc の一致検査（C-2 / `godot_fork_web_template_emcc_assert`）
は、`release_version` の合う `web.metadata` があればそちらを witness に使うので、
このファイルは実質、存在しさえすればよい。

作る側（macOS）:

```bash
./dist/release-handoff.sh put --version "$V"
```

- **リリースが存在し、かつ draft のままでなければ拒否する。**
- tarball は一時ディレクトリで作る。**`artifacts/release/` の中では作らない** ——
  そこに置けばどのレーンも宣言していないアセットになり、行集合の照合が die する。

**渡さないもの:**

- **macOS エディタの zip と macOS テンプレートの zip**（合わせて数百 MB）。
  `--uploaded-lane` は「アップロードすること」と「アセットが `--out` に
  あること」の 2 つだけを免除する。**検証は 1 つも免除しない** ——
  バイトは GitHub が配信している digest と、公開 Provenance は draft 本文と、
  それぞれ照合する。metadata の全スキーマは引き続き必須で、該当する整合性・
  レーン間一致検査も通常どおり走る。
- **これがホストの順序が固定である理由。** 逆順にすると、Windows ホストに
  macOS のアセット実体を置かなければならなくなる。Ubuntu が間に入るのは、
  Windows が公開前に落とす（C-4）handoff を Ubuntu が読み、Ubuntu の出力を
  Windows が読むから。

配置（Ubuntu と Windows）:

```bash
./dist/release-handoff.sh get --version "$V"
```

- 展開の前に、GitHub が配信している digest とバイトを照合する ——
  `--uploaded-lane` が信頼するのと同じ witness。
- `web_emcc.txt` はこれ自身がフォークルート直下に置く。
- **`artifacts/release/SHA256SUMS.txt` が、引き渡しに無い行を既に持っていれば
  拒否する。**その行は後続のパッケージング実行が足したものであり、引き渡しの
  3 行版で上書きすると黙って巻き戻る。

この経路の前提は `$REPO` に対して認証済みの `gh` だけで、それは全ホストが
どのみち必要とするもの（§0）。手で運ぶものも、書き写す値も無い。

Ubuntu 側と Windows 側も、前回リリースの資産が `artifacts/release/` に残って
いれば先に退避する（§0-D）。

---

## フェーズ L: Ubuntu ホスト

Ubuntu 24.04 LTS x86_64 が、macOS の draft ができた後、Windows が handoff を
落とす（C-4）前に `editor-linux` レーンを切る。パッケージャはそれ以外のホストを
拒否する。このフェーズはアップロードも公開もしない。冒頭の Actions ワークフローで
代替できる。

### L-0. Ubuntu 固有の前提

- **Godot の Linux ビルド依存、Python 3、SCons。** `gates/setup-godot-fork.sh` が
  scons ビルドに入りうるため。
- **Clang。** 以下のすべての手順で C / C++ コンパイラとして export する。Linux の CI
  がネイティブ CLI とランタイムをビルドするコンパイラに揃えるため。
- **`PATH` 上の CMake と Ninja。** ネイティブビルドに使う。Godot の依存一覧には
  含まれず、`gates/setup-buildtools.sh` はエディタ同梱用のコピーを置くだけ。
- **binutils。** パッケージャが `readelf` で各 ELF ファイルの glibc 要件を読む。
- **.NET SDK は macOS 側と同じバージョン。** `corelib_framework` の一致検査のため。
- 必須の prebuilt 軸は `host` + `web-wasm32`。

### L-1. 引き渡しを受け取り、2 つのコミットを確認する

```bash
cd <DEV>
export CC=clang CXX=clang++
./dist/release-handoff.sh get --version "$V"
grep -E '^(dn2cpp_commit|fork_commit)=' artifacts/release/editor-macos.metadata
git rev-parse HEAD              # → dn2cpp_commit
git -C <FORK> rev-parse HEAD    # → fork_commit
```

違うものがあれば、先に進む前にそのコミットをチェックアウトする（§0-C）。
パッケージャは `dn2cpp_commit` でない dn2cpp ツリーを拒否するが、フォークを
`fork_commit` と照合するものはこのホストに無い。フォークの食い違いが表面化する
のは C-5、つまりビルドをすべて終えた後になる。

### L-2. セットアップと Linux エディタのパッケージ

```bash
./gates/setup-buildtools.sh
./gates/setup-emsdk.sh
./gates/selfhost-emit.sh
mkdir -p artifacts/logs
./gates/setup-godot-fork.sh 2>&1 | tee artifacts/logs/setup-godot-fork.log
./dist/package-editor-linux.sh --version "$V" --dn2cpp-commit \
    "$(sed -n 's/^dn2cpp_commit=//p' artifacts/release/editor-macos.metadata)" \
    2>&1 | tee artifacts/logs/pkg-editor-linux.log
```

- `engine hash:` が macOS 側で控えた値と一致すること（C-1 と同じ）。
- パッケージャは、追跡ファイルに未コミットの変更があるフォークと、マネージド
  アセンブリのソース以下に未追跡ファイルがあるフォークを拒否する。
- パッケージャは自分のアーカイブを展開し、Ubuntu 24.04 より新しい glibc を要求する
  x86_64 の ELF ファイルがあれば拒否し、展開したエディタとテンプレートで
  `gates/build-and-run-godot-editor-export.sh` を走らせる。
- 末尾は `OK: .../Godot-$V-linux-x86_64.tar.gz`。`SHA256SUMS.txt` には触らない。
  その行は Windows 側で足す（C-3b）。

`artifacts/release/editor-linux.metadata` と
`artifacts/release/Godot-$V-linux-x86_64.tar.gz` を Windows ホストの 1 つの
ディレクトリに移す。C-3b はそれを `$LINUX_OUT` として読む。

---

## フェーズ C: Windows ホスト

シェルは Git Bash / MSYS。

### C-0. Windows 固有の前提

- **ホストに Python 3 を入れる。** `resolve_python` の候補は `python3` /
  `python` / `py -3` の 3 つだけで、同梱 Emscripten SDK が持つ portable
  CPython は候補に入らない（あれは `EMSDK_PYTHON` として `emcc.exe` にだけ
  渡される）。`dist/package-editor-windows.sh` は manifest の読み出しから
  zip の作成まで全部これを使う。逃げ道は `DN2CPP_PYTHON` の明示だけ。
- **`CMAKE_CXX_COMPILER=cl` を export する。**

  ```bash
  export CMAKE_CXX_COMPILER=cl
  ```

  `gates/_common.sh` はこの値を見たときだけ `vcvarsall x64` を取り込む
  （`is_msvc_compiler` → `ensure_msvc_env`、source 時に実行）。設定しないと
  素の Git Bash には `cl.exe` も `INCLUDE` / `LIB` も無く、prebuilt runtime の
  host 軸の configure が失敗する。そして **`dist/package-toolchain.sh` は
  それを警告で流して `prebuilt/` ごと削除し、exit 0 で終わる。**
  失敗が表面化するのは、その後 `dist/package-editor-windows.sh` が
  `the staged toolchain carries no prebuilt/host` で die するとき。
  （Developer Command Prompt から起動した Git Bash でも同じ効果が得られる。）
- **Godot と同じ Android NDK を入れる。** 無いと `dist/package-toolchain.sh` は android 軸を
  黙って外し（情報行 1 行）、`dist/package-editor-windows.sh` が
  `missing prebuilt axes` で die する。回避は `--allow-partial-prebuilt` のみ
  だが、それはノートの `prebuilt_axes` を劣化させる。
  Windows の必須軸は `host` + `android-arm64-v8a` + `web-wasm32` の 3 つ
  （iOS 軸は Windows ではビルドできないので要求されない）。
- **.NET SDK は macOS 側と同じバージョン。** 違うと `corelib_framework` の
  一致検査で die する。
- **フォークエディタと同じバージョンの公式 .NET エクスポートテンプレートを
  インストールする。** Windows のパッケージング smoke はカスタムテンプレート欄を
  両方とも空のままにし、Godot の通常のバージョン検索で release / debug を
  エクスポートして、各 exe を対応する公式テンプレートと比較する。

### C-1. セットアップ（macOS と同じ 2 本 + self-host + fork）

チェックアウトは `main` ではなく、macOS 側が使った dn2cpp のコミット（§0-C）。
C-3 も同じことを拒否で強制するが、その拒否は `gates/setup-godot-fork.sh` の
あとに来る。ここでやれば無料、あとで食らえばそのビルド 1 本分の損。

```bash
cd <DEV>
export CMAKE_CXX_COMPILER=cl
./gates/setup-buildtools.sh
./gates/setup-emsdk.sh
./dist/release-preflight.sh "$V"
./gates/selfhost-emit.sh
mkdir -p artifacts/logs
./gates/setup-godot-fork.sh 2>&1 | tee artifacts/logs/setup-godot-fork.log
```

`engine hash:` が macOS 側で控えた値と一致すること。**違ったらここで止める。**
一致しないまま進めると `engine_provenance` の照合で必ず die する。

`gates/setup-godot-fork-web.sh` は **走らせない**。Web テンプレート bundle は
1 リリースに 1 本で、macOS 側でビルドした Release / Debug のペアを含む。

### C-2. emcc の一致を先に確認する

```bash
python -c "import json;print(json.load(open('artifacts/toolchain/dn2cpp-toolchain-0.1.0-windows-x86_64/emsdk/emsdk.json'))['emcc_version'])"
sed -n 's/^emcc=//p' artifacts/release/web.metadata
```

**2 つが一致すること。** 一致しないと C-3 が die する。Windows 側に逃げ道は
無い（Web テンプレートのペアをビルドし直せるのは macOS 側だけ）。

### C-3. Windows エディタをパッケージ

```bash
./dist/package-editor-windows.sh --version "$V" --dn2cpp-commit \
    "$(sed -n 's/^dn2cpp_commit=//p' artifacts/release/editor-macos.metadata)" \
    2>&1 | tee artifacts/logs/pkg-editor-windows.log
```

確認:

- `official ... Windows template:` の 2 行が、対応する `.official` エンジンを示す
- `web template:  emcc matches the bundled toolchain (.../artifacts/release/web.metadata)`
- `prebuilt:` に host / android / web の 3 軸が並ぶ
- smoke の 2 ゲートが緑
- 末尾 `OK: ...-windows-x86_64.zip`

```bash
grep '^fork_commit=' artifacts/release/editor-windows.metadata   # macOS 側と同じ SHA
wc -l < artifacts/release/SHA256SUMS.txt                          # → 4
```

### C-3b. Linux エディタを取り込む

`$LINUX_OUT` は L-2 の 2 ファイルを置いたディレクトリ。

```bash
LINUX_ASSET="Godot-$V-linux-x86_64.tar.gz"
grep -E '^(release_version|asset|asset_sha256)=' "$LINUX_OUT/editor-linux.metadata"
shasum -a 256 "$LINUX_OUT/$LINUX_ASSET"     # → 上の asset_sha256
cp "$LINUX_OUT/editor-linux.metadata" "$LINUX_OUT/$LINUX_ASSET" artifacts/release/
awk -v asset="$LINUX_ASSET" 'substr($0, index($0, "  ") + 2) != asset' \
    artifacts/release/SHA256SUMS.txt > artifacts/release/SHA256SUMS.linux.tmp
printf '%s  %s\n' "$(sed -n 's/^asset_sha256=//p' artifacts/release/editor-linux.metadata)" \
    "$LINUX_ASSET" >> artifacts/release/SHA256SUMS.linux.tmp
mv -f artifacts/release/SHA256SUMS.linux.tmp artifacts/release/SHA256SUMS.txt
wc -l < artifacts/release/SHA256SUMS.txt    # → 5
```

- `release_version` が `$V`、`asset` が `$LINUX_ASSET` で、計算したハッシュが
  `asset_sha256` と一致すること。違えば止めて 2 ファイルを移し直す。metadata は
  手で直さない。
- `$LINUX_OUT` が `artifacts/release` そのものなら `cp` は飛ばす。
- `awk` が同じアセットの既存行を落とすので、やり直しても 5 行のまま。

### C-4. 引き渡しアセットを落とす

```bash
./dist/release-handoff.sh drop --version "$V"
```

この時点で中身は消費済み。ここまでは `get` をやり直せる。冪等で、アセットが
無ければ 1 行出して exit 0。

### C-5. dry-run

```bash
./dist/release-github.sh --version "$V" --prev-version "$PREV" \
  --lane editor-windows --lane editor-linux \
  --uploaded-lane editor-macos --uploaded-lane web --uploaded-lane macos \
  --publish --dry-run
```

- **ここでの `--publish` は無害で、「レーン外のアセットがあれば拒否」の
  リハーサルになる。** C-4 の忘れが本番の公開ではなくここで表面化する。
- `--uploaded-lane` は「そのレーンを active にする」+「アセットは既にリリース上に
  ある」の 2 つを意味する。**全 5 レーンを指定すること。**
- 各 uploaded レーンについて
  `on the release as ..., digest and published notes agree` が出ること。
- 公開されるノートをレンダリングするのはこのホスト。`--dry-run` でも本文は
  実際に書き出されるので、本文と `docs/EDITOR-GUIDE.ja.md` への固定リンク 2 本は
  ここで読む。

### C-6. 本番 + 公開

```bash
./dist/release-github.sh --version "$V" --prev-version "$PREV" \
  --lane editor-windows --lane editor-linux \
  --uploaded-lane editor-macos --uploaded-lane web --uploaded-lane macos \
  --publish 2>&1 | tee artifacts/logs/release-windows.log
```

draft のうちは `SHA256SUMS.txt` が先、アセットは小さい順。公開済みリリースへ
追記する場合はアセットが先で `SHA256SUMS.txt` が最後（リリースが、まだ載って
いないアセットを名指す瞬間を作らないため）。どちらもスクリプトが選ぶ。

---

## フェーズ D: 公開後の確認

```bash
gh release view "$V" --repo "$REPO" --json isDraft,isPrerelease,targetCommitish,assets \
  --jq '{isDraft, isPrerelease, targetCommitish, assets:[.assets[]|{name,digest}]}'
gh api "repos/$REPO/releases/latest" --jq .tag_name
```

- `isDraft: false`
- `isPrerelease` は 4.8.0 のみ true。両版を公開した後も Latest は 4.7.2 のタグ。
- アセットは 6 点（エディタ 3 + テンプレート 2 + `SHA256SUMS.txt`）。今はこれが
  `--publish` の強制した内容でもあり、単にこちらが確認するだけのものではない
- `targetCommitish` がタグを張ったフォークのコミット

```bash
gh release view "$V" --repo "$REPO" --json body --jq .body | grep -n '@@'   # → 何も出ないこと
gh release view "$V" --repo "$REPO" --json body --jq .body | grep -n '<!--' # → 何も出ないこと
```

（スクリプトもレンダリング時に同じ 2 つを検査して die するが、公開本文を
目で確認する価値はある。）

```bash
gh release view "$V" --repo "$REPO" --json body --jq .body \
  | grep -o 'https://github.com/[^ )]*/docs/[^ )]*' | sort -u \
  | xargs -n1 curl -sfI -o /dev/null -w '%{http_code} %{url_effective}\n'   # → すべて 200
```

この抽出対象は、ノートにあるコミット固定のガイドリンク 2 本。公開前の検査は
すべてローカルのツリーに対して行われている —— そのコミットでそのパスを GitHub
が配信するかを尋ねたものは、ここまで 1 つも無い。フラグメントはサーバへ
送られないので、200 はページの存在を言うだけでアンカーの着地点については何も
言わない。照合先のスラグ規則は `gates/build-and-run-doc-claims.sh` の近似なので、
検証節へのリンクを開いて目で見ること。

最後に、実際にダウンロードして展開できることを 1 度だけ確認する:
`SHA256SUMS.txt` の照合 → macOS なら `xattr -dr com.apple.quarantine`、
Windows なら zip のブロック解除、Linux なら `tar -xzf`。

---

## リリースノート

- **原本は `dist/release-notes-template.md`（日本語）。** リリースページの本文を
  直接編集してはいけない。`dist/release-github.sh` の再実行だけが本文を変える。
- **公開本文は 4 節だけ:** 概要、前回リリースからの変更、ダウンロード、最小限の
  Provenance。ダウンロード節はアセット表や検証コマンドを重複掲載せず、GitHub の
  Assets 一覧、`SHA256SUMS.txt`、ガイド本体、ガイドの検証節を案内する。
  ダウンロードした人が次にやること —— インストール、動作要件、各プラットフォーム
  へのエクスポート、トラブルシューティング、既知の制限、ライセンス条項 —— は
  `docs/EDITOR-GUIDE.ja.md` にあり、ノートはそれをコミット固定でリンクする。
  公開した日に言っていたことを、リンクが以後も言い続けるため。
- **リリースごとに手で書くのは「前回リリースからの変更」だけ**で、そのうちでも
  箇条書き本文と compare の URL だけ。見出しのバージョン名は
  `@@PREV_VERSION@@` で、`--prev-version` から bind される。他の動的な値は、検査済み
  のチェックアウトから導出するか、レーン metadata の公開用部分集合から bind する。
  **箇条書きが古いままなのを検出する仕組みは無い** —— 手を入れ忘れてもノートは
  何事もなくレンダリングされ、1 つ前のリリースの内容を説明したまま公開される。
- 公開 Provenance は、エンジンの provenance、dn2cpp commit、Web の
  emcc/Emscripten 情報、macOS テンプレート抽出元の SHA に限定する。Web と macOS の
  行は、そのレーンがアクティブなときだけ出る。
- **ガイドを直すのはエディタの挙動や固定的な利用要件が変わったときで、リリースを
  切るときではない。**リリースごとに変わる同梱ツールの具体的なバージョンは
  ガイドに置かない。公開 Provenance から省いた値も、レーン metadata と成果物内の
  記録には残る。
- `@@DOCS_REF@@` はリリースを切る時点のこのリポジトリの `HEAD`。リリースに
  必要なガイド変更は通常の PR で取り込んでから、対象コミットを固定する（§0-C）。
  `dist/release-github.sh` は `--dry-run` でも、`origin/main` から `HEAD` を
  辿れることと、ガイドに未コミットの変更がないことを検査する。
- **GitHub は段落内の単一改行を改行として描画する。**したがってテンプレートは
  **1 段落 = 1 行**で書く。折り返すと公開本文が改行だらけになる。
- metadata の必須キーと公開本文の binding は別の契約。レーン表は、本文に出さない
  記録も含む全スキーマを引き続き必須とし、該当するアセット・hash・レーン間整合性
  の検査も変えない。公開本文から値を消しても metadata キーは消さない。
  テンプレートの `@@KEY@@` は、それより小さい公開 binding 集合の**部分集合**で
  なければならない。未 bind の `@@KEY@@` が 1 つでも残るとレンダリングが die する。
- `<!--lane:NAME-->` は、行頭に置いて後ろに本文があればその 1 行、単独なら
  `<!--/lane-->` までのブロックを、そのレーンを含まない構成では丸ごと落とす。
  `!NAME` は否定。**入れ子にはできない**（内側の `-->` が外側を早く閉じ、
  残りが本文としてリリースページに出る）。存在しないレーン名は die。
- `dist/` の md にも `docs/EDITOR-GUIDE.ja.md` にも、Emscripten / Node.js /
  cmake / ninja のバージョンを直書きしない。ピンと metadata が唯一の出所。
  公開本文に残す同梱ツール版は Web の Emscripten 情報だけで、プレースホルダから
  受け取る。cmake / ninja / Node.js は本文に載せない。直書きは
  `gates/build-and-run-doc-claims.sh` が落とす。

---

## トラブルシューティング

**まず `--dry-run`。** read-only で全プリコンディションを実走する。認識が
食い違ったときに議論する必要はない。

| 症状 | 原因と対処 |
|---|---|
| `--version must read <major>.<minor>.<patch>-dn2cpp.<X>.<Y>, got: ...` | 形式違反。`<base>-dn2cpp.<X>.<Y>` 以外は受け付けない |
| `--version base X != the fork's version.py (Y)` | フォークのチェックアウトが別のベース |
| `lanes 'A' and 'B' disagree on engine_provenance` | 2 ホストのエンジンのソースが違う。片方をビルドし直す |
| `... disagree on corelib_framework` | 2 ホストの .NET SDK が違う |
| `... disagree on dn2cpp_commit` | 後続のホストが別のコミットからパッケージした。macOS のコミットを `--dn2cpp-commit` に渡して切り直す（§L-2、§C-3） |
| `--dn2cpp-commit names X, but this tree is at Y` | X をチェックアウトする。Ubuntu と Windows では X は引き渡しの `editor-macos.metadata` にある値 |
| `the working tree is not X — it carries changes of its own` | commit / stash / 削除のいずれか。untracked も対象 —— 追跡ファイルと同じように束へ入るため |
| `the packaged X editor was built from A, but the tag would name B` | パッケージ時と現在のフォーク HEAD が違う。ビルドし直すか `--commit A` |
| `is not reachable from origin/...` | push していない。フォークまたは dn2cpp を push する |
| `HEAD (...) is not reachable from the dn2cpp origin/...` | ノートは作業中の `HEAD` のガイドにリンクする。§0-A で push 済みの dn2cpp のリリース対象コミットを使う。 |
| `... has uncommitted changes, and the notes would link ...` | 固定したコミットのクリーンなチェックアウトを使う。ガイド変更がリリースに必要なら PR をマージし、そのコミットを全ホストの対象としてフェーズ 0 から再開する。 |
| `the guide the notes link is missing: ...` | フォークではなく dn2cpp のチェックアウトで実行する。あるいは `dist/release-github.sh` の `GUIDE=` を直さずにガイドを rename した（過去の全リリースのリンクも 404 になる） |
| `SHA256SUMS.txt does not describe exactly the active lanes' assets` | `rows for no active lane` なら前バージョンの資産が `--out` に残っている（§0-D）。それ以外はレーンの名指し忘れか、先回りして足した行 |
| `the notes on release ... do not mention KEY=...` | 手元の metadata の公開 Provenance が公開中のノートと食い違う。**手で直さず**、パッケージしたホストからコピーし直す |
| `no working Python 3 interpreter found` | Windows。ホストに Python 3 を入れる |
| `the staged toolchain carries no prebuilt/host` | Windows なら `CMAKE_CXX_COMPILER=cl` の未設定をまず疑う。`dist/package-toolchain.sh` のログ（`prebuilt-host-configure.log`）に本当の原因がある |
| `missing prebuilt axes: android-arm64-v8a ...` | NDK / emsdk / Xcode が無い。入れるのが本筋 |
| `the Web template and the bundled toolchain were linked by different emcc` | `FORCE=1 gates/setup-godot-fork-web.sh` → `dist/package-web-template.sh --version "$V"` の順でビルドし直す（macOS 側のみ） |
| `predates the current sources` | `gates/selfhost-emit.sh` を走らせてビルドし直す |
| `the fork root has no web_emcc.txt` | Windows。このファイルを置くのは `dist/release-handoff.sh get` なので、それを走らせ直す（§B） |
| `release ... carries assets no active lane declares` | 引き渡し tarball を落とし忘れている（C-4）。名前がそれ以外なら、手でアップロードしたか、今回の実行でレーンを名指し忘れたか —— 対処は両方ともメッセージが出す |
| `put` が拒否: リリースが draft ではない | 既に公開済み。引き渡すものは残っていない |
| `get` が拒否: リリースに引き渡しアセットが無い | macOS 側で `put` していないか、既に `drop` した |
| `get` が拒否: ダウンロードした tarball が配信中の digest と一致しない | 壊れたダウンロード。やり直す |
| `get` が拒否: 手元の `SHA256SUMS.txt` に引き渡しに無い行がある | Windows のパッケージングか Linux の取り込みが既に後続行を足している。引き渡しの方が古く、工程はもう先（C-3、C-3b） |

**紛らわしいが失敗ではないログ:**

- Web エクスポート smoke 末尾の `Terminated: 15 ... http.server` —— 後片付けの
  SIGTERM。
- `gates/setup-godot-fork.sh` のログに混ざる非英語の MSBuild 出力 —— ホストの
  ロケール。

**検証用のヘルパを `gates/` の外に置かないこと。** `gates/_common.sh` は
`BASH_SOURCE[1]`（source した側）からリポジトリルートを導く。ルートを検証する
ガードは無いので、リポジトリ外のスクリプトから source すると die せず、
別のディレクトリをルートと信じたまま静かに走る。

**アセットを触らずノート本文だけ直したいとき:** そのリリースが持つ全レーン
（この手順で切ったリリースなら 5 レーン）を `--uploaded-lane` で宣言して再実行
する。アップロード対象が空になり、`SHA256SUMS.txt` の再アップロードとノートの
再レンダリングだけが走る。それらのレーンの metadata と、ちょうどそれらの行を
持つ `SHA256SUMS.txt` が手元に揃っていることが条件。

---

## やってはいけないこと

1. **前回リリースの資産を残したまま新バージョンをビルドしない。** ディレクトリごと
   退避する（§0-D）。
2. **全レーンが載ったあとに、レーンの部分集合で `dist/release-github.sh` を
   再実行しない。** `--lane` / `--uploaded-lane` に無いレーンはノートから
   ブロックごと落ち、`SHA256SUMS.txt` の行も消える。一方 GitHub 上のアセットは
   残る ——「Windows エディタが添付されているのに、ノートは無いと言い、
   `SHA256SUMS.txt` にも行が無い」リリースになる。**スクリプトはこれを検出
   しない。**やり直すときは常に全レーンを名指す。
3. **macOS 側で `--publish` しない。** draft のまま渡す。引き渡しアセットが
   載っている間は機構的にも拒否されるが、それは C-4 で落とすまでの間だけ。
4. **macOS 側で `SHA256SUMS.txt` に Windows や Linux のエディタの行を加えない。**
5. **`--uploaded-lane` 用の metadata を手で書かない。** パッケージしたホストの
   ものをそのままコピーする。必須キーの集合はバージョンをまたいで増えるので
   （`node_version` はある版で追加された）、**古い metadata を手直しして新しい
   バージョンを名乗らせることはできない**。
6. **セットアップ 2 本を `--out` 付きで走らせない。**
7. **リリースページの本文を web UI で編集しない。**次の再実行で消える。
8. **`--allow-partial-prebuilt` を常用しない。** 前提が入っていないことの
   宣言であって、回避策ではない。
9. **リリースへ手でアセットをアップロードしない。** `--publish` はどのレーンも
   宣言していないアセットがあれば拒否し、それが自分の置いたものか流出かを
   区別できない。

---

## 署名について（ダウンロード側への告知事項）

- **macOS エディタは ad-hoc 署名のみで、公証（notarize）されていない。**
  ブラウザ経由でダウンロードすると quarantine 属性が付き、起動を拒否される。
  リンク先のエディタ利用ガイドに `xattr -dr com.apple.quarantine` の手順がある。
  （`spctl --master-disable` を案内しないこと。）
- **Windows エディタは未署名。** SmartScreen が発行元不明と報告する。
  身元を保証するのは `SHA256SUMS.txt` とパッケージ内の `RELEASE.txt` だけ。

どちらも現状の仕様で、署名の残作業は
[GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen) で管理する。

---

## 未検証（この手順で裏が取れていない項目）

- **まっさらな状態からの所要時間。** 上の表はビルドキャッシュが効いた状態で
  1 ホスト 1 回測っただけで、初回のビルドは測っていない。
- **Windows で `CMAKE_CXX_COMPILER=cl` を設定しなくても、既に vcvars 済みの
  シェルなら通るか** —— コード上は `ensure_msvc_env` が何もせず、cmake の
  既定検出に委ねられる。通る可能性はあるがコードからは断定できない。
  設定しておくのが安全。
- **`web_emcc.txt` の内容がホスト間で必ず一致するか** —— スタンプは `emcc` の
  版文字列で、同じピンの SDK なら一致するはずだが、ホスト差が出ないことを
  保証する検査は無い。emcc の一致は `web.metadata` を witness に取る側で
  担保されるので実害は Web エクスポートゲートのキャッシュキーだけだが、
  実測はしていない。
