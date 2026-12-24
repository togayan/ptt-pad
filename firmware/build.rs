use std::{env, fs, path::PathBuf};

fn main() {
    // フラッシュの配置（ブートローダー配下の ACTIVE 領域）。値は bootloader/memory.x と揃える
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap());
    fs::copy("memory.x", out.join("memory.x")).unwrap();
    println!("cargo:rustc-link-search={}", out.display());
    println!("cargo:rerun-if-changed=memory.x");

    // 更新の署名を確かめる公開鍵（ed25519, 32 バイト）。update-pubkey.hex の 16 進 64 文字
    // 0 だけなら「未設定」で、どの更新も受け付けない（tools/sign_image.py keygen で作った公開鍵を入れる）
    let hex = fs::read_to_string("update-pubkey.hex").expect("update-pubkey.hex がありません");
    let hex: String = hex.lines().filter(|l| !l.trim_start().starts_with('#')).collect::<String>()
        .chars().filter(|c| !c.is_whitespace()).collect();
    assert!(hex.len() == 64 && hex.chars().all(|c| c.is_ascii_hexdigit()), "update-pubkey.hex は 16 進 64 文字にしてください");
    let key: Vec<u8> = (0..32).map(|i| u8::from_str_radix(&hex[i * 2..i * 2 + 2], 16).unwrap()).collect();
    fs::write(out.join("update_pubkey.bin"), key).unwrap();
    println!("cargo:rerun-if-changed=update-pubkey.hex");
}
