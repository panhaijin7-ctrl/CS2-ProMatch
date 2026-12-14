#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    let mut args = std::env::args_os().skip(1);
    if args.next().as_deref() == Some(std::ffi::OsStr::new("--launch-local-bot-session")) {
        if let (Some(root), Some(steam)) = (args.next(), args.next()) {
            let map = args.next().and_then(|value| value.into_string().ok());
            cs2_bot_improver_plus_panel_lib::run_local_bot_session(std::path::Path::new(&root), std::path::Path::new(&steam), map.as_deref());
        }
        return;
    }
    cs2_bot_improver_plus_panel_lib::run();
}
