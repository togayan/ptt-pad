//! 管理用の HID（2 つ目のインターフェース）。バージョンの確認と、PC から新しいファームを送って入れ替える（DFU）。
//!
//! キーと LED の HID（Usage Page 0xFF00）とは別のインターフェース（Usage Page 0xFF01）で、64 バイトの入出力。
//! レポート ID なし。PC → ボードのコマンドの先頭 1 バイトが種類、返事の先頭 1 バイトは同じ種類、2 バイト目が状態。
//!
//!   0x01 INFO    → [0x01, 0, プロトコル版, ファーム major, minor, patch, フラグ, 最大サイズ(u32 LE), 入れ替えの状態]
//!   0x10 BEGIN   [size u32 LE, crc32 u32 LE] → 受け取りを始める（それまでの受け取りは捨てる）
//!   0x11 DATA    [offset u32 LE, len u8, データ(最大 56 バイト)] → 4096 バイトごと（と最後）に
//!                [0x11, 0, 受け取り済みのバイト数 u32 LE] を返す。順番が違えば [0x11, 4, 期待する offset]
//!   0x14 SIG     [番号 0 か 1, 32 バイト] → 署名（ed25519, 64 バイト）の前半と後半。FINISH の前に両方送る
//!   0x12 FINISH  → 全体の CRC32、先頭のベクター、署名を確かめ、入れ替えを予約して再起動する（返事は先に返す）
//!   0x13 ABORT   → 受け取りを捨てる
//!
//! 署名: 送ったイメージ全体（4 バイトの倍数にそろえたもの）の SHA-512 を、update-pubkey.hex の公開鍵で検証する
//! （embassy-boot の ed25519 検証と同じ方式）。署名が無い・合わないものは、入れ替えを予約しない
//! ＝ブートローダーは、署名の確認を通ったものしか入れ替えない（予約できるのは、このファームだけ）。
//!
//! 状態: 0 成功, 1 いまは受け付けない（入れ替え待ちなど）, 2 引数が不正, 3 フラッシュのエラー,
//!       4 順番が違う, 5 CRC が合わない, 6 ファームとして不正（先頭のベクターがおかしい）,
//!       7 署名が無い・合わない, 8 公開鍵が未設定（ファームに署名の鍵が入っていない）
//!
//! 書いた新しいファームは、再起動するとブートローダーが ACTIVE と入れ替える。新しいファームが起動して数秒動いて
//! mark_booted を呼ばなければ、次の起動でブートローダーが元のファームに戻す（ウォッチドッグの再起動も同じ扱い）。

use core::cell::RefCell;

use embassy_boot_rp::{AlignedBuffer, BlockingFirmwareState, FirmwareUpdaterConfig, State};
use embassy_rp::watchdog::Watchdog;
use embassy_time::{with_timeout, Duration, Timer};
use embassy_usb::class::hid::{HidReader, HidWriter};
use embassy_usb_driver::Driver;
use embedded_storage::nor_flash::{NorFlash, ReadNorFlash};

/// 管理用 HID のレポート記述子。入力 64 バイト、出力 64 バイト、レポート ID なし。
pub const MGMT_DESCRIPTOR: &[u8] = &[
    0x06, 0x01, 0xff, // Usage Page (Vendor Defined 0xFF01)
    0x09, 0x01, // Usage (1)
    0xa1, 0x01, // Collection (Application)
    0x15, 0x00, 0x26, 0xff, 0x00, 0x75, 0x08, // 値 0..255, 8 ビット
    0x95, 0x40, 0x09, 0x02, 0x81, 0x02, // Input: 64 バイト
    0x95, 0x40, 0x09, 0x03, 0x91, 0x02, // Output: 64 バイト
    0xc0,
];

pub const PROTOCOL: u8 = 2;

/// 更新の署名を確かめる公開鍵（build.rs が update-pubkey.hex から作る）。
static UPDATE_PUBKEY: [u8; 32] = *include_bytes!(concat!(env!("OUT_DIR"), "/update_pubkey.bin"));
/// ACTIVE 領域の大きさ（memory.x の FLASH と同じ値）。これより大きいファームは受け取らない。
pub const ACTIVE_SIZE: u32 = 128 * 1024;
/// ACTIVE 領域の先頭アドレス（memory.x の FLASH の ORIGIN と同じ値）。
const ACTIVE_BASE: u32 = 0x1000_7000;
const BLOCK: usize = 4096;
const DATA_MAX: usize = 56;

/// ファームのバージョン。PttPad は、同梱の .bin の中からこの並びを探して、いま載っているものと比べる。
/// 並び: "PTTPADFW" + major + minor + patch + プロトコル版
#[used]
#[no_mangle]
pub static FW_INFO: [u8; 12] = [
    b'P', b'T', b'T', b'P', b'A', b'D', b'F', b'W',
    parse(env!("CARGO_PKG_VERSION_MAJOR")),
    parse(env!("CARGO_PKG_VERSION_MINOR")),
    parse(env!("CARGO_PKG_VERSION_PATCH")),
    PROTOCOL,
];

const fn parse(s: &str) -> u8 {
    let b = s.as_bytes();
    let mut v: u32 = 0;
    let mut i = 0;
    while i < b.len() {
        v = v * 10 + (b[i] - b'0') as u32;
        i += 1;
    }
    v as u8
}

const fn crc_table() -> [u32; 256] {
    let mut t = [0u32; 256];
    let mut i = 0;
    while i < 256 {
        let mut c = i as u32;
        let mut k = 0;
        while k < 8 {
            c = if c & 1 != 0 { 0xEDB8_8320 ^ (c >> 1) } else { c >> 1 };
            k += 1;
        }
        t[i] = c;
        i += 1;
    }
    t
}
static CRC_TABLE: [u32; 256] = crc_table();

/// CRC-32（zlib / PNG と同じ多項式）。c は前回の値（最初は 0）。
fn crc32_update(c: u32, data: &[u8]) -> u32 {
    let mut c = !c;
    for &b in data {
        c = CRC_TABLE[((c ^ b as u32) & 0xff) as usize] ^ (c >> 8);
    }
    !c
}

fn u32_at(b: &[u8], i: usize) -> u32 {
    u32::from_le_bytes([b[i], b[i + 1], b[i + 2], b[i + 3]])
}

const ST_OK: u8 = 0;
const ST_BUSY: u8 = 1;
const ST_ARGS: u8 = 2;
const ST_FLASH: u8 = 3;
const ST_ORDER: u8 = 4;
const ST_CRC: u8 = 5;
const ST_IMAGE: u8 = 6;
const ST_SIG: u8 = 7;
const ST_NOKEY: u8 = 8;

/// 公開鍵が設定されているか。全部 0 は「未設定」（ed25519 としては 0 も有効な点で、弱い鍵になるので、必ずここで断る）。
fn key_set() -> bool {
    UPDATE_PUBKEY.iter().any(|&b| b != 0) && salty::PublicKey::try_from(&UPDATE_PUBKEY).is_ok()
}

/// 管理用 HID の処理。戻らない。
pub async fn run<'d, D, DFU, STATE>(
    mut reader: HidReader<'d, D, 64>,
    mut writer: HidWriter<'d, D, 64>,
    config: FirmwareUpdaterConfig<DFU, STATE>,
    watchdog: &RefCell<Watchdog>,
    wd_timeout: Duration,
) -> !
where
    D: Driver<'d>,
    DFU: NorFlash,
    STATE: NorFlash,
{
    let FirmwareUpdaterConfig { mut dfu, state } = config;
    let mut aligned = AlignedBuffer([0u8; 1]);
    let mut fstate = BlockingFirmwareState::new(state, &mut aligned.0);

    // 起動して少し動いたら「正常に起動した」と印を付ける。付けないと、次の再起動でブートローダーが元のファームに戻す
    Timer::after_secs(3).await;
    let _ = fstate.mark_booted();

    let mut size: u32 = 0;
    let mut crc: u32 = 0;
    let mut received: u32 = 0; // 受け取ったバイト数
    let mut flushed: u32 = 0; // DFU に書き終えたバイト数
    let mut active = false;
    let mut sig = [0u8; 64];
    let mut sig_have: u8 = 0;
    let mut blk = [0u8; BLOCK];
    let mut blk_len: usize = 0;

    let mut buf = [0u8; 64];
    loop {
        let n = match reader.read(&mut buf).await {
            Ok(n) => n,
            Err(_) => continue,
        };
        if n == 0 {
            continue;
        }
        let mut resp = [0u8; 64];
        let cmd = buf[0];
        resp[0] = cmd;
        let mut reboot = false;
        match cmd {
            0x01 => {
                resp[2] = PROTOCOL;
                resp[3] = FW_INFO[8];
                resp[4] = FW_INFO[9];
                resp[5] = FW_INFO[10];
                // bit0: ブートローダー配下で動いている, bit1: 署名の公開鍵が入っている（無いと更新を受け付けない）
                resp[6] = 1 | if key_set() { 2 } else { 0 };
                resp[7..11].copy_from_slice(&ACTIVE_SIZE.to_le_bytes());
                resp[11] = match fstate.get_state() {
                    Ok(State::Boot) => 0,
                    Ok(State::Swap) => 1,
                    Ok(State::Revert) => 2,
                    Ok(State::DfuDetach) => 3,
                    Err(_) => 255,
                };
            }
            0x10 if n >= 9 => {
                let sz = u32_at(&buf, 1);
                resp[1] = if sz == 0 || sz > ACTIVE_SIZE || sz % 4 != 0 {
                    ST_ARGS
                } else if !matches!(fstate.get_state(), Ok(State::Boot)) {
                    // 入れ替えの前後で、まだ「正常」の印が付いていない間は始めない
                    ST_BUSY
                } else {
                    size = sz;
                    crc = u32_at(&buf, 5);
                    received = 0;
                    flushed = 0;
                    blk_len = 0;
                    sig_have = 0;
                    active = true;
                    ST_OK
                };
            }
            0x11 if n >= 6 => {
                let off = u32_at(&buf, 1);
                let len = buf[5] as usize;
                if !active {
                    resp[1] = ST_BUSY;
                } else if len == 0 || len > DATA_MAX || 6 + len > n || received + len as u32 > size || blk_len + len > BLOCK {
                    resp[1] = ST_ARGS;
                } else if off != received {
                    resp[1] = ST_ORDER;
                    resp[2..6].copy_from_slice(&received.to_le_bytes());
                } else {
                    blk[blk_len..blk_len + len].copy_from_slice(&buf[6..6 + len]);
                    blk_len += len;
                    received += len as u32;
                    if blk_len == BLOCK || received == size {
                        // 1 ブロック（4096 バイト）たまったら、そのセクターを消して書く
                        let ok = dfu.erase(flushed, flushed + BLOCK as u32).is_ok()
                            && dfu.write(flushed, &blk[..blk_len]).is_ok();
                        if ok {
                            flushed += blk_len as u32;
                            blk_len = 0;
                            resp[1] = ST_OK;
                            resp[2..6].copy_from_slice(&received.to_le_bytes());
                        } else {
                            active = false;
                            resp[1] = ST_FLASH;
                        }
                    } else {
                        continue; // ブロックの途中では返事をしない（PC は 4096 バイトごとに待つ）
                    }
                }
            }
            0x14 if n >= 34 => {
                let part = buf[1] as usize;
                if !active {
                    resp[1] = ST_BUSY;
                } else if part > 1 {
                    resp[1] = ST_ARGS;
                } else {
                    sig[part * 32..part * 32 + 32].copy_from_slice(&buf[2..34]);
                    sig_have |= 1 << part;
                    resp[1] = ST_OK;
                }
            }
            0x12 => {
                resp[1] = if !active || received != size || blk_len != 0 {
                    ST_ORDER
                } else if !image_ok(&mut dfu, size) {
                    ST_IMAGE
                } else if !crc_ok(&mut dfu, size, crc) {
                    ST_CRC
                } else if sig_have != 3 {
                    ST_SIG
                } else if !key_set() {
                    ST_NOKEY
                } else if {
                    // 署名の計算は、数秒かかるかもしれない。その間だけウォッチドッグを止める（終わったら動かし直す）
                    watchdog.borrow_mut().stop();
                    let ok = sig_ok(&mut dfu, size, &sig);
                    watchdog.borrow_mut().start(wd_timeout);
                    !ok
                } {
                    ST_SIG
                } else if fstate.mark_updated().is_err() {
                    ST_FLASH
                } else {
                    reboot = true;
                    ST_OK
                };
                if resp[1] != ST_OK {
                    active = false;
                }
            }
            0x13 => {
                active = false;
                resp[1] = ST_OK;
            }
            _ => resp[1] = ST_ARGS,
        }
        let _ = with_timeout(Duration::from_millis(500), writer.write(&resp)).await;
        if reboot {
            // 返事が PC に届く時間を置いて再起動。ブートローダーが入れ替える
            Timer::after_millis(300).await;
            cortex_m::peripheral::SCB::sys_reset();
        }
    }
}

/// 先頭のベクターが「このボードの ACTIVE に置くファーム」らしいか。
/// 初期スタックポインタが RAM の中、リセットベクターが ACTIVE の中（Thumb なので最下位ビットが 1）。
fn image_ok<DFU: ReadNorFlash>(dfu: &mut DFU, size: u32) -> bool {
    let mut v = [0u8; 8];
    if size < 8 || dfu.read(0, &mut v).is_err() {
        return false;
    }
    let sp = u32_at(&v, 0);
    let reset = u32_at(&v, 4);
    (0x2000_0000..=0x2004_2000).contains(&sp)
        && reset & 1 == 1
        && (ACTIVE_BASE..ACTIVE_BASE + ACTIVE_SIZE).contains(&(reset & !1))
}

fn crc_ok<DFU: ReadNorFlash>(dfu: &mut DFU, size: u32, expect: u32) -> bool {
    let mut c = 0u32;
    let mut off = 0u32;
    let mut b = [0u8; 256];
    while off < size {
        let n = core::cmp::min(256, (size - off) as usize);
        if dfu.read(off, &mut b[..n]).is_err() {
            return false;
        }
        c = crc32_update(c, &b[..n]);
        off += n as u32;
    }
    c == expect
}

/// DFU に置いたイメージ全体の SHA-512 に対する署名を、公開鍵で確かめる（embassy-boot の ed25519 検証と同じ方式）。
fn sig_ok<DFU: ReadNorFlash>(dfu: &mut DFU, size: u32, sig: &[u8; 64]) -> bool {
    if !key_set() {
        return false;
    }
    let Ok(public_key) = salty::PublicKey::try_from(&UPDATE_PUBKEY) else {
        return false;
    };
    let Ok(signature) = salty::Signature::try_from(sig);
    let mut h = salty::Sha512::new();
    let mut off = 0u32;
    let mut b = [0u8; 256];
    while off < size {
        let n = core::cmp::min(256, (size - off) as usize);
        if dfu.read(off, &mut b[..n]).is_err() {
            return false;
        }
        h.update(&b[..n]);
        off += n as u32;
    }
    let digest: [u8; 64] = h.finalize();
    public_key.verify(&digest, &signature).is_ok()
}
