# 版番号の決まり

ファームと PttPad は、リリースで 1 つの zip にまとめて配るので、**版は 1 つ**にします。

**ファームの版 = PttPad の版 = `v*` タグの番号**（例: タグ `v0.2.2` なら、両方とも `0.2.2`）。
片方だけを直したリリースでも、両方を同じ番号に上げます。

## 版を書く場所

次の 3 か所を、同じ番号にします。

| ファイル | 変えるところ |
| --- | --- |
| `firmware/Cargo.toml` | `[package]` の `version` |
| `firmware/Cargo.lock` | `name = "ptt-pad"` のすぐ下の `version`（CI は `--locked` なので、ずれるとビルドが失敗します。同じ番号の他のクレートは変えない） |
| `host/PttPad.csproj` | `<Version>` |

ファームの版は、ビルドした `.bin` の中にも入り、PttPad はそれを読んで「ファームが古いか」を判断します。

次の 2 つは、リリースの版ではないので、揃えません。

- `bootloader/Cargo.toml` の `version`: ブートローダーは PC から更新しないので、配る版とは別です。
- `firmware/src/main.rs` の `device_release`: USB の「機器の版」で、HID の形が変わったときだけ変えます。

## リリースの手順

1. 上の 3 か所を新しい番号にする PR を出して、`main` にマージする。
2. GitHub の Releases → Draft a new release で、タグ `vX.Y.Z`（Target は `main`）、Release label は **None** で Publish する。
3. Actions の `release` で、`sign` ジョブを承認する（Review deployments → `release`）。

番号の一致は、リリースの最初のジョブ（`check-tag`）が `tools/check_versions.py` で確かめます。
タグと上の 3 か所が 1 つでも違うと、ビルドも署名もせずに失敗します（`v0.2.2-rc1` のようなタグは、`0.2.2` と比べます）。

タグを作る前に手元で確かめるには、`python3 tools/check_versions.py v0.2.2` を実行します。

失敗したときは、版を直す PR をマージしてから、リリースとタグを削除して作り直します
（タグは ruleset で守っているので、削除できるのは本人だけです）。
