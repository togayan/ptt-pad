use std::{env, fs, path::PathBuf};

fn main() {
    // RP2040 のメモリ配置（boot2 256B + フラッシュ 2MB 想定、RAM 264KB）
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap());
    fs::copy("memory.x", out.join("memory.x")).unwrap();
    println!("cargo:rustc-link-search={}", out.display());
    println!("cargo:rerun-if-changed=memory.x");
}
