#![allow(non_snake_case)]

pub mod json;
pub mod model;

#[cfg(windows)]
mod win_ext;

#[cfg(windows)]
pub use win_ext::{DllCanUnloadNow, DllGetClassObject, DllMain};
