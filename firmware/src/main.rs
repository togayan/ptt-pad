//! 外付けスイッチ（または BOOTSEL）を押すと、PC に Win+Alt+K (Windows 11 の会議ミュート切り替え) を送る。
//! RP2040 を USB HID キーボードとして見せる。さらにベンダー定義の HID インターフェースを持ち、
//! PC から「通話の状態」を出力レポートで受け取って、外付け LED を「話せる時だけ」点灯する。
//! 押した瞬間にはファームが LED を先に切り替え（楽観的更新）、あとから PC が送る状態で答え合わせする。
//! ボード上の LED (GP25) は使わない。

#![no_std]
#![no_main]

use embassy_executor::Spawner;
use embassy_futures::join::join4;
use embassy_rp::bind_interrupts;
use embassy_rp::bootsel::is_bootsel_pressed;
use embassy_rp::gpio::{Input, Level, Output, Pull};
use embassy_rp::peripherals::USB;
use embassy_rp::usb::{Driver, InterruptHandler};
use embassy_time::{Instant, Timer};
use embassy_sync::blocking_mutex::raw::CriticalSectionRawMutex;
use embassy_sync::signal::Signal;
use core::sync::atomic::{AtomicBool, AtomicU32, AtomicU8, Ordering};
use embassy_usb::class::hid::{
    HidBootProtocol, HidReaderWriter, HidSubclass, HidWriter, ReportId, RequestHandler, State,
};
use embassy_usb::control::OutResponse;
use embassy_usb::{Builder, Config};
use panic_halt as _;

bind_interrupts!(struct Irqs {
    USBCTRL_IRQ => InterruptHandler<USB>;
});

/// HID 修飾キーのビット: 左Alt = bit2, 左GUI(Windowsキー) = bit3
const MOD_LALT: u8 = 1 << 2;
const MOD_LGUI: u8 = 1 << 3;
/// HID キーコード: K
const KEY_K: u8 = 0x0e;

/// 外付け LED の向き。GPIO -> 抵抗 -> LED -> GND の配線なら true（High で点灯）。
/// 電源側につないだ場合は false にする。LED のピン自体は main() 内の `Output::new(p.PIN_14, ..)` で変える。
const LED_ACTIVE_HIGH: bool = true;

/// BOOTSEL ボタンも操作に使うか。外付けスイッチだけにしたいときは false。
const USE_BOOTSEL: bool = true;

/// ボタンを押してから、PC からの状態を無視する時間 (ms)。
/// Teams の画面が変わって PttPad が読み取るまでに古い状態が届き、LED が一瞬戻るのを防ぐ。
const HOLDOFF_MS: u32 = 2000;

/// 通話の状態（PC から届く出力レポートの値）。
/// 0 = 通話外（消灯）, 1 = ミュート中（消灯）, 2 = 話せる（点灯）
const STATE_IDLE: u8 = 0;
const STATE_MUTED: u8 = 1;
const STATE_LIVE: u8 = 2;

/// 現在の LED 用の状態。
static STATE: AtomicU8 = AtomicU8::new(STATE_IDLE);
/// 最後にボタンを押した時刻 (ms, 32 ビットで折り返し)。HAS_PRESS が true のときだけ有効。
static LAST_PRESS_MS: AtomicU32 = AtomicU32::new(0);
static HAS_PRESS: AtomicBool = AtomicBool::new(false);
/// STATE が変わったことを LED タスクへ知らせる。
static LED_DIRTY: Signal<CriticalSectionRawMutex, ()> = Signal::new();

fn now_ms() -> u32 {
    Instant::now().as_millis() as u32
}

/// ベンダー定義 HID の記述子: 出力 1 バイト（0 = 通話外, 1 = ミュート中, 2 以上 = 話せる）。
/// 入力 1 バイトも宣言しているが、現状は使わない。
const VENDOR_DESCRIPTOR: &[u8] = &[
    0x06, 0x00, 0xff, // Usage Page (Vendor Defined 0xFF00)
    0x09, 0x01, // Usage (1)
    0xa1, 0x01, // Collection (Application)
    0x15, 0x00, 0x26, 0xff, 0x00, 0x75, 0x08, 0x95, 0x01, // 値 0..255, 8 ビット x 1
    0x09, 0x02, 0x91, 0x02, // Output: 通話の状態
    0x09, 0x03, 0x81, 0x02, // Input: （将来用）
    0xc0,
];

/// 出力レポートを受け取って STATE に反映するハンドラ。
/// 割り込み OUT エンドポイントと、コントロール転送 (SET_REPORT) の両方で使う。
struct StateHandler;

impl RequestHandler for StateHandler {
    fn set_report(&mut self, _id: ReportId, data: &[u8]) -> OutResponse {
        if let Some(&v) = data.first() {
            // ボタンを押した直後は、古い状態で上書きされないよう無視する
            let in_holdoff = HAS_PRESS.load(Ordering::Relaxed)
                && now_ms().wrapping_sub(LAST_PRESS_MS.load(Ordering::Relaxed)) < HOLDOFF_MS;
            if !in_holdoff {
                let state = match v {
                    0 => STATE_IDLE,
                    1 => STATE_MUTED,
                    _ => STATE_LIVE,
                };
                // Cortex-M0+ には atomic の RMW 命令が無いので、load と store を使う
                if STATE.load(Ordering::Relaxed) != state {
                    STATE.store(state, Ordering::Relaxed);
                    LED_DIRTY.signal(());
                }
            }
        }
        OutResponse::Accepted
    }
}

/// ボタンを押した瞬間に LED を先に切り替える。通話外 (IDLE) のときは何もしない。
fn optimistic_toggle() {
    LAST_PRESS_MS.store(now_ms(), Ordering::Relaxed);
    HAS_PRESS.store(true, Ordering::Relaxed);
    let next = match STATE.load(Ordering::Relaxed) {
        STATE_MUTED => STATE_LIVE,
        STATE_LIVE => STATE_MUTED,
        _ => return,
    };
    STATE.store(next, Ordering::Relaxed);
    LED_DIRTY.signal(());
}

/// 標準ブートキーボードの HID レポート記述子（入力 8 バイト / LED 出力 1 バイト）
const KEYBOARD_DESCRIPTOR: &[u8] = &[
    0x05, 0x01, 0x09, 0x06, 0xa1, 0x01, // Generic Desktop / Keyboard / Collection(Application)
    0x05, 0x07, 0x19, 0xe0, 0x29, 0xe7, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08,
    0x81, 0x02, // 修飾キー 8 ビット
    0x95, 0x01, 0x75, 0x08, 0x81, 0x01, // 予約 1 バイト
    0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x95, 0x05, 0x75, 0x01, 0x91, 0x02, // LED 出力 5 ビット
    0x95, 0x01, 0x75, 0x03, 0x91, 0x01, // LED パディング 3 ビット
    0x05, 0x07, 0x19, 0x00, 0x29, 0xff, 0x15, 0x00, 0x26, 0xff, 0x00, 0x95, 0x06, 0x75, 0x08,
    0x81, 0x00, // キーコード 6 個
    0xc0,
];

/// 外付けスイッチ（Low で押下）または BOOTSEL が押されているか
fn pressed(switch: &Input<'_>, bootsel: &mut embassy_rp::Peri<'_, embassy_rp::peripherals::BOOTSEL>) -> bool {
    switch.is_low() || (USE_BOOTSEL && is_bootsel_pressed(bootsel.reborrow()))
}

/// 8 バイトのキーボード入力レポートを作る
fn report(modifiers: u8, key: u8) -> [u8; 8] {
    [modifiers, 0, key, 0, 0, 0, 0, 0]
}

#[embassy_executor::main]
async fn main(_spawner: Spawner) {
    let p = embassy_rp::init(Default::default());
    let mut bootsel = p.BOOTSEL;

    // 外付けタクトスイッチ: GP16（基板の 21 番ピン）と GND（23 番ピンなど）の間につなぐ。
    // 内蔵プルアップを使うので、押すと Low。別のピンにするときは PIN_16 を変える。
    // 注意: GP16 は W5500 の SPI (MISO) と共用のピン。ファームは W5500 を使わないが、実機で要確認。
    let switch = Input::new(p.PIN_16, Pull::Up);

    // 外付け LED のピン。変えたいときはここだけ（例: p.PIN_15）。
    let mut led = Output::new(p.PIN_14, Level::Low);

    // --- USB デバイスの設定 ---
    let driver = Driver::new(p.USB, Irqs);

    let mut config = Config::new(0x1209, 0x0001); // pid.codes のテスト用 VID/PID
    config.manufacturer = Some("ptt-pad");
    config.product = Some("ptt-pad keyboard");
    config.serial_number = Some("0001");
    config.max_power = 100;
    config.max_packet_size_0 = 64;

    let mut config_descriptor = [0u8; 256];
    let mut bos_descriptor = [0u8; 256];
    let mut control_buf = [0u8; 64];
    let mut kbd_state = State::new();
    let mut vendor_state = State::new();
    let mut vendor_handler_ctrl = StateHandler;
    let mut vendor_handler_out = StateHandler;

    let mut builder = Builder::new(
        driver,
        config,
        &mut config_descriptor,
        &mut bos_descriptor,
        &mut [], // MSOS 記述子は不要
        &mut control_buf,
    );

    let mut writer = HidWriter::<_, 8>::new(
        &mut builder,
        &mut kbd_state,
        embassy_usb::class::hid::Config {
            report_descriptor: KEYBOARD_DESCRIPTOR,
            request_handler: None,
            poll_ms: 10,
            max_packet_size: 8,
            hid_subclass: HidSubclass::Boot,
            hid_boot_protocol: HidBootProtocol::Keyboard,
        },
    );

    // ベンダー定義インターフェース（PC -> ボードの出力レポートを受ける）
    let vendor = HidReaderWriter::<_, 1, 1>::new(
        &mut builder,
        &mut vendor_state,
        embassy_usb::class::hid::Config {
            report_descriptor: VENDOR_DESCRIPTOR,
            request_handler: Some(&mut vendor_handler_ctrl),
            poll_ms: 10,
            max_packet_size: 8,
            hid_subclass: HidSubclass::No,
            hid_boot_protocol: HidBootProtocol::None,
        },
    );
    let (vendor_reader, _vendor_writer) = vendor.split();

    let mut usb = builder.build();
    let usb_fut = usb.run();

    // --- スイッチ（と BOOTSEL）を見張って、押した瞬間に LED を先に切り替え、Win+Alt+K を 1 回送る ---
    let button_fut = async {
        loop {
            if pressed(&switch, &mut bootsel) {
                optimistic_toggle();
                let _ = writer.write(&report(MOD_LGUI | MOD_LALT, KEY_K)).await;
                Timer::after_millis(30).await;
                let _ = writer.write(&report(0, 0)).await;

                // 押しっぱなしでも連打しないよう、離すまで待つ（チャタリング対策込み）
                while pressed(&switch, &mut bootsel) {
                    Timer::after_millis(10).await;
                }
                Timer::after_millis(30).await;
            }
            Timer::after_millis(10).await;
        }
    };

    // ベンダー HID の割り込み OUT エンドポイントから出力レポートを受ける
    let vendor_fut = vendor_reader.run(false, &mut vendor_handler_out);

    // STATE の変化に合わせて LED を切り替える（話せる時だけ点灯）
    let led_fut = async {
        loop {
            LED_DIRTY.wait().await;
            let lit = STATE.load(Ordering::Relaxed) == STATE_LIVE;
            led.set_level(if lit == LED_ACTIVE_HIGH { Level::High } else { Level::Low });
        }
    };

    join4(usb_fut, button_fut, vendor_fut, led_fut).await;
}
