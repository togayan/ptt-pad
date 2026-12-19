//! BOOTSEL ボタンを押すと、PC に Win+Alt+K (Windows 11 の会議ミュート切り替え) を送る。
//! RP2040 を USB HID キーボードとして見せる。さらにベンダー定義の HID インターフェースを持ち、
//! PC から「ミュート中 (1) / 解除 (0)」を出力レポートで受け取って、外付け LED を点灯・消灯する。
//! ボード上の LED (GP25) は使わない。

#![no_std]
#![no_main]

use embassy_executor::Spawner;
use embassy_futures::join::join4;
use embassy_rp::bind_interrupts;
use embassy_rp::gpio::{Level, Output};
use embassy_rp::bootsel::is_bootsel_pressed;
use embassy_rp::peripherals::USB;
use embassy_rp::usb::{Driver, InterruptHandler};
use embassy_time::Timer;
use embassy_sync::blocking_mutex::raw::CriticalSectionRawMutex;
use embassy_sync::signal::Signal;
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
/// 電源側につないだ場合は false にする。LED のピン自体は main() 内の `LED_PIN` の行で変える。
const LED_ACTIVE_HIGH: bool = true;

/// PC から届いた「ミュート中か」の状態。受け口 (USB) から LED タスクへ渡す。
static MUTED: Signal<CriticalSectionRawMutex, bool> = Signal::new();

/// ベンダー定義 HID の記述子: 出力 1 バイト（0 = ミュート解除, 0 以外 = ミュート中）。
/// 入力 1 バイトも宣言しているが、現状は使わない。
const VENDOR_DESCRIPTOR: &[u8] = &[
    0x06, 0x00, 0xff, // Usage Page (Vendor Defined 0xFF00)
    0x09, 0x01, // Usage (1)
    0xa1, 0x01, // Collection (Application)
    0x15, 0x00, 0x26, 0xff, 0x00, 0x75, 0x08, 0x95, 0x01, // 値 0..255, 8 ビット x 1
    0x09, 0x02, 0x91, 0x02, // Output: ミュート状態
    0x09, 0x03, 0x81, 0x02, // Input: （将来用）
    0xc0,
];

/// 出力レポートを受け取って MUTED に流すハンドラ。
/// 割り込み OUT エンドポイントと、コントロール転送 (SET_REPORT) の両方で使う。
struct MuteHandler;

impl RequestHandler for MuteHandler {
    fn set_report(&mut self, _id: ReportId, data: &[u8]) -> OutResponse {
        if let Some(&v) = data.first() {
            MUTED.signal(v != 0);
        }
        OutResponse::Accepted
    }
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

/// 8 バイトのキーボード入力レポートを作る
fn report(modifiers: u8, key: u8) -> [u8; 8] {
    [modifiers, 0, key, 0, 0, 0, 0, 0]
}

#[embassy_executor::main]
async fn main(_spawner: Spawner) {
    let p = embassy_rp::init(Default::default());
    let mut bootsel = p.BOOTSEL;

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
    let mut vendor_handler_ctrl = MuteHandler;
    let mut vendor_handler_out = MuteHandler;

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

    // --- BOOTSEL を見張って、押した瞬間に Win+Alt+K を 1 回送る ---
    let button_fut = async {
        loop {
            if is_bootsel_pressed(bootsel.reborrow()) {
                let _ = writer.write(&report(MOD_LGUI | MOD_LALT, KEY_K)).await;
                Timer::after_millis(30).await;
                let _ = writer.write(&report(0, 0)).await;

                // 押しっぱなしでも連打しないよう、離すまで待つ（チャタリング対策込み）
                while is_bootsel_pressed(bootsel.reborrow()) {
                    Timer::after_millis(10).await;
                }
                Timer::after_millis(30).await;
            }
            Timer::after_millis(10).await;
        }
    };

    // ベンダー HID の割り込み OUT エンドポイントから出力レポートを受ける
    let vendor_fut = vendor_reader.run(false, &mut vendor_handler_out);

    // MUTED の変化に合わせて LED を点灯・消灯
    let led_fut = async {
        loop {
            let muted = MUTED.wait().await;
            led.set_level(if muted == LED_ACTIVE_HIGH { Level::High } else { Level::Low });
        }
    };

    join4(usb_fut, button_fut, vendor_fut, led_fut).await;
}
