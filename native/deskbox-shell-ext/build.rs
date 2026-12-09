use std::{env, path::PathBuf};

fn main() {
    println!("cargo:rerun-if-changed=deskbox_shell_ext.def");
    if env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows")
        && env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc")
    {
        let manifest_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").unwrap());
        let def_path = manifest_dir.join("deskbox_shell_ext.def");
        println!("cargo:rustc-cdylib-link-arg=/DEF:{}", def_path.display());
    }
}
