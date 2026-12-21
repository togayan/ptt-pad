//! ptt-pad 4 キー版ファーム (RP2040 / Embassy)。
//!
//! USB では「ベンダー定義の HID デバイス」1 つに見える（ドライバー不要）。キーボードにはならない。
//! - 入力レポート (ボード → PC, 1 バイト): 押されているキーのビットマスク
//!     bit0..bit3 = キー1..キー4（前面から見て左から 1, 2, 3, 4）, bit4 = BOOTSEL（USE_BOOTSEL が true のとき）
//!   変化したときと、1 秒ごとに送る。
//! - 出力レポート (PC → ボード, 4 バイト): キー1..キー4 の LED の動作
//!     0 = 消灯, 1 = 点灯, 2 = ゆっくり点滅 (1 Hz), 3 = 速い点滅 (4 Hz)
//! 書き込みモード命令: 出力レポートが [0xB0, 0x07, 0xF0, 0xA5] のとき、USB ブートローダー（UF2 ドライブ）へ再起動する。
//!   LED の値は 0..3 なので、0xB0 などを含む普通の LED 指示とは取り違えない（ケースを開けて BOOTSEL を押す代わり）。
//! PC から最初の出力レポートが来るまでは、押している間そのキーの LED が点く（ハードの確認用）。
//! 役目（Teams のミュートなど）は PC 側のソフトが決める。ボード上の LED (GP25) は使わない。
//!
//! USB にはもう 1 つ、管理用の HID（Usage Page 0xFF01, 64 バイト）がある（mgmt.rs）。バージョンの確認と、
//! PC から新しいファームを送って更新する（ブートローダー配下で動く。ストレージとしては見えない）。

#![no_std]
#![no_main]

mod mgmt;

use core::cell::RefCell;
use core::sync::atomic::{AtomicBool, AtomicU8, Ordering};

use embassy_executor::Spawner;
use embassy_boot_rp::FirmwareUpdaterConfig;
use embassy_futures::join::join5;
use embassy_rp::flash::{Blocking, Flash};
use embassy_rp::watchdog::Watchdog;
use embassy_sync::blocking_mutex::Mutex;
use embassy_rp::bind_interrupts;
use embassy_rp::bootsel::is_bootsel_pressed;
use embassy_rp::gpio::{Input, Level, Output, Pull};
use embassy_rp::peripherals::USB;
use embassy_rp::usb::{Driver, InterruptHandler};
use embassy_time::{with_timeout, Duration, Instant, Timer};
use embassy_usb::class::hid::{
    HidBootProtocol, HidReaderWriter, HidSubclass, ReportId, RequestHandler, State,
};
use embassy_usb::control::OutResponse;
use embassy_usb::{Builder, Config};
use panic_halt as _;

bind_interrupts!(struct Irqs {
    USBCTRL_IRQ => InterruptHandler<USB>;
});

/// ウォッチドッグの時間。固まったら再起動する。更新直後の新しいファームが固まったときは、元のファームに戻る。
const WATCHDOG_TIMEOUT: Duration = Duration::from_secs(4);
const FLASH_SIZE: usize = 2 * 1024 * 1024;

/// キーの数。
const KEY_COUNT: usize = 4;

/// LED の向き。GPIO -> 330Ω -> LED のアノード、カソード -> GND の配線なら true（High で点灯）。
const LED_ACTIVE_HIGH: bool = true;

/// BOOTSEL ボタンも入力（bit4）として送るか。
const USE_BOOTSEL: bool = true;
const BOOTSEL_BIT: u8 = 4;

/// チャタリング対策: 同じ値が続いたサンプル数（10 ms 間隔）。
const DEBOUNCE_SAMPLES: u8 = 2;
/// 状態が変わらなくても入力レポートを再送する間隔 (ms)。
const RESEND_MS: u32 = 1000;

/// LED の動作（出力レポートの値）。
const MODE_OFF: u8 = 0;
const MODE_ON: u8 = 1;
const MODE_BLINK_SLOW: u8 = 2;
const MODE_BLINK_FAST: u8 = 3;

/// 各キーの LED の動作。PC から届いた出力レポートを入れる。
static LED_MODE: [AtomicU8; KEY_COUNT] = [
    AtomicU8::new(MODE_OFF),
    AtomicU8::new(MODE_OFF),
    AtomicU8::new(MODE_OFF),
    AtomicU8::new(MODE_OFF),
];
/// PC から出力レポートを受け取ったか。false の間は「押している間だけ点灯」（ローカルエコー）。
static HOST_CONTROL: AtomicBool = AtomicBool::new(false);
/// 書き込みモード（USB ブートローダー）へ入る命令。LED の値 (0..3) には現れない値の並び。
const BOOT_COMMAND: [u8; 4] = [0xB0, 0x07, 0xF0, 0xA5];
/// 書き込みモード命令を受けた。
static BOOT_REQUEST: AtomicBool = AtomicBool::new(false);
/// いま押されているキーのビットマスク（デバウンス後）。
static PRESSED: AtomicU8 = AtomicU8::new(0);

fn now_ms() -> u32 {
    Instant::now().as_millis() as u32
}

/// ベンダー定義 HID のレポート記述子。
/// 入力 1 バイト（キーのビットマスク）、出力 4 バイト（キーごとの LED の動作）。レポート ID なし。
const VENDOR_DESCRIPTOR: &[u8] = &[
    0x06, 0x00, 0xff, // Usage Page (Vendor Defined 0xFF00)
    0x09, 0x01, // Usage (1)
    0xa1, 0x01, // Collection (Application)
    0x15, 0x00, 0x26, 0xff, 0x00, 0x75, 0x08, // 値 0..255, 8 ビット
    0x95, 0x01, 0x09, 0x02, 0x81, 0x02, // Input: 1 バイト（キーのビットマスク）
    0x95, 0x04, 0x09, 0x03, 0x91, 0x02, // Output: 4 バイト（LED の動作）
    0xc0,
];

/// 出力レポートを受け取って LED_MODE に反映するハンドラ。
/// 割り込み OUT エンドポイントと、コントロール転送 (SET_REPORT) の両方で使う。
struct LedHandler;

impl RequestHandler for LedHandler {
    fn set_report(&mut self, _id: ReportId, data: &[u8]) -> OutResponse {
        if data == BOOT_COMMAND {
            BOOT_REQUEST.store(true, Ordering::Relaxed);
            return OutResponse::Accepted;
        }
        // LED の値は 0..3 だけ。それ以外を含むレポートは無視する（ほかの命令の取り違えを防ぐ）
        if data.iter().take(KEY_COUNT).any(|&m| m > MODE_BLINK_FAST) {
            return OutResponse::Accepted;
        }
        for (i, &mode) in data.iter().take(KEY_COUNT).enumerate() {
            LED_MODE[i].store(mode, Ordering::Relaxed);
        }
        HOST_CONTROL.store(true, Ordering::Relaxed);
        OutResponse::Accepted
    }
}

fn set_led(led: &mut Output<'_>, on: bool) {
    led.set_level(if on == LED_ACTIVE_HIGH { Level::High } else { Level::Low });
}

#[embassy_executor::main]
async fn main(_spawner: Spawner) {
    let p = embassy_rp::init(Default::default());
    let mut bootsel = p.BOOTSEL;

    // ブートローダーが入れたウォッチドッグを、このファームの設定で引き継ぐ（led_fut で定期的に feed する）
    let mut watchdog = Watchdog::new(p.WATCHDOG);
    watchdog.start(WATCHDOG_TIMEOUT);

    // 更新用のフラッシュ（DFU 領域と、入れ替えの状態の領域）
    let flash = Flash::<_, Blocking, FLASH_SIZE>::new_blocking(p.FLASH);
    let flash = Mutex::new(RefCell::new(flash));
    let updater_config = FirmwareUpdaterConfig::from_linkerfile_blocking(&flash, &flash);

    // --- ピン配置（Pico のピン番号）。前面から見て、キー1 が左端、キー4 が右端 ---
    //   キー1: LED = 19 番ピン GP14, スイッチ = 20 番ピン GP15
    //   キー2: LED = 11 番ピン GP8,  スイッチ = 12 番ピン GP9
    //   キー3: LED = 6 番ピン GP4,   スイッチ = 7 番ピン GP5
    //   キー4: LED = 1 番ピン GP0,   スイッチ = 2 番ピン GP1
    // スイッチは片側を GPIO、もう片側を GND につなぐ（内蔵プルアップを使うので、押すと Low）。
    let mut leds = [
        Output::new(p.PIN_14, Level::Low),
        Output::new(p.PIN_8, Level::Low),
        Output::new(p.PIN_4, Level::Low),
        Output::new(p.PIN_0, Level::Low),
    ];
    let switches = [
        Input::new(p.PIN_15, Pull::Up),
        Input::new(p.PIN_9, Pull::Up),
        Input::new(p.PIN_5, Pull::Up),
        Input::new(p.PIN_1, Pull::Up),
    ];

    // --- USB デバイスの設定 ---
    let driver = Driver::new(p.USB, Irqs);

    let mut config = Config::new(0x1209, 0x0001); // pid.codes のテスト用 VID/PID
    config.manufacturer = Some("ptt-pad");
    config.product = Some("ptt-pad 4key");
    config.serial_number = Some("0001");
    config.device_release = 0x0200; // 0.2: 4 キー版（HID の形が v0.1 系と違う）
    config.max_power = 100;
    config.max_packet_size_0 = 64;

    let mut config_descriptor = [0u8; 256];
    let mut bos_descriptor = [0u8; 256];
    let mut control_buf = [0u8; 64];
    let mut state = State::new();
    let mut handler_ctrl = LedHandler;
    let mut handler_out = LedHandler;
    let mut mgmt_state = State::new();

    let mut builder = Builder::new(
        driver,
        config,
        &mut config_descriptor,
        &mut bos_descriptor,
        &mut [], // MSOS 記述子は不要
        &mut control_buf,
    );

    let hid = HidReaderWriter::<_, 4, 1>::new(
        &mut builder,
        &mut state,
        embassy_usb::class::hid::Config {
            report_descriptor: VENDOR_DESCRIPTOR,
            request_handler: Some(&mut handler_ctrl),
            poll_ms: 5,
            max_packet_size: 8,
            hid_subclass: HidSubclass::No,
            hid_boot_protocol: HidBootProtocol::None,
        },
    );
    let (reader, mut writer) = hid.split();

    // 管理用の HID（バージョン確認と更新）。キー/LED の HID とは別のインターフェース
    let mgmt_hid = HidReaderWriter::<_, 64, 64>::new(
        &mut builder,
        &mut mgmt_state,
        embassy_usb::class::hid::Config {
            report_descriptor: mgmt::MGMT_DESCRIPTOR,
            request_handler: None,
            poll_ms: 1,
            max_packet_size: 64,
            hid_subclass: HidSubclass::No,
            hid_boot_protocol: HidBootProtocol::None,
        },
    );
    let (mgmt_reader, mgmt_writer) = mgmt_hid.split();

    let mut usb = builder.build();
    let usb_fut = usb.run();

    // PC からの出力レポート（割り込み OUT）を受ける
    let reader_fut = reader.run(false, &mut handler_out);

    // --- スイッチを読んで、変化したら（と 1 秒ごとに）入力レポートを送る ---
    let button_fut = async {
        let mut last_raw: u8 = 0;
        let mut same: u8 = 0;
        let mut stable: u8 = 0;
        let mut sent: Option<u8> = None;
        let mut last_sent_ms = now_ms();
        loop {
            let mut raw = 0u8;
            for (i, sw) in switches.iter().enumerate() {
                if sw.is_low() {
                    raw |= 1 << i;
                }
            }
            if USE_BOOTSEL && is_bootsel_pressed(bootsel.reborrow()) {
                raw |= 1 << BOOTSEL_BIT;
            }

            if raw == last_raw {
                if same < DEBOUNCE_SAMPLES {
                    same += 1;
                }
            } else {
                last_raw = raw;
                same = 0;
            }
            if same >= DEBOUNCE_SAMPLES && stable != raw {
                stable = raw;
                PRESSED.store(stable, Ordering::Relaxed);
            }

            let now = now_ms();
            if sent != Some(stable) || now.wrapping_sub(last_sent_ms) >= RESEND_MS {
                // PC が読んでいなくても止まらないよう、時間を区切って送る
                let r = with_timeout(Duration::from_millis(50), writer.write(&[stable])).await;
                if matches!(r, Ok(Ok(()))) {
                    sent = Some(stable);
                }
                last_sent_ms = now;
            }
            Timer::after_millis(10).await;
        }
    };

    let mgmt_fut = mgmt::run(mgmt_reader, mgmt_writer, updater_config);

    // --- LED: 起動時に左から右へ順番に点灯し、あとは PC の指示（最初の指示が来るまでは押している間だけ点灯） ---
    let led_fut = async {
        for led in leds.iter_mut() {
            set_led(led, true);
            Timer::after_millis(120).await;
            set_led(led, false);
            watchdog.feed(WATCHDOG_TIMEOUT);
        }
        loop {
            watchdog.feed(WATCHDOG_TIMEOUT);
            if BOOT_REQUEST.load(Ordering::Relaxed) {
                // 全部点灯して、USB の応答が返る時間を置いてから、ブートローダーへ
                for led in leds.iter_mut() {
                    set_led(led, true);
                }
                Timer::after_millis(200).await;
                embassy_rp::rom_data::reset_to_usb_boot(0, 0);
                loop {
                    Timer::after_millis(1000).await; // ここには戻らない
                }
            }
            let now = now_ms();
            let pressed = PRESSED.load(Ordering::Relaxed);
            let host = HOST_CONTROL.load(Ordering::Relaxed);
            for (i, led) in leds.iter_mut().enumerate() {
                let on = if host {
                    match LED_MODE[i].load(Ordering::Relaxed) {
                        MODE_ON => true,
                        MODE_BLINK_SLOW => (now / 500) % 2 == 0,
                        MODE_BLINK_FAST => (now / 125) % 2 == 0,
                        _ => false,
                    }
                } else {
                    pressed & (1 << i) != 0
                };
                set_led(led, on);
            }
            Timer::after_millis(20).await;
        }
    };

    join5(usb_fut, reader_fut, button_fut, led_fut, mgmt_fut).await;
}
