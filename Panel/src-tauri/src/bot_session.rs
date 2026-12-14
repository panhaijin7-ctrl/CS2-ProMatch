use crate::mode_files::{apply_launch_mode, BotSessionFiles, LaunchMode};
use std::io::{self, BufRead, BufReader, Write};
use std::path::Path;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};
use sysinfo::{ProcessRefreshKind, ProcessesToUpdate, System, UpdateKind};

#[cfg(windows)]
mod platform {
    use std::io;
    use std::mem::{size_of, zeroed};
    use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
    use std::path::Path;
    use windows_sys::Win32::Foundation::{INVALID_HANDLE_VALUE, WAIT_ABANDONED, WAIT_OBJECT_0, WAIT_TIMEOUT};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Module32FirstW, Module32NextW, MODULEENTRY32W, TH32CS_SNAPMODULE,
    };
    use windows_sys::Win32::System::Threading::{CreateMutexW, ReleaseMutex, WaitForSingleObject};

    pub(crate) struct StartupLock(OwnedHandle);
    impl StartupLock {
        pub(crate) fn acquire(_root: &Path) -> io::Result<Self> {
            // The desktop full-match shortcut takes this same mutex while loading its local components.
            let name: Vec<u16> = "Local\\CS2-Bot-Improver-FullMatch\0".encode_utf16().collect();
            unsafe {
                let raw = CreateMutexW(std::ptr::null(), 0, name.as_ptr());
                if raw.is_null() { return Err(io::Error::last_os_error()); }
                let handle = OwnedHandle::from_raw_handle(raw);
                match WaitForSingleObject(raw, 0) {
                    WAIT_OBJECT_0 | WAIT_ABANDONED => Ok(Self(handle)),
                    WAIT_TIMEOUT => Err(io::Error::other("另一项 CS2 启动操作正在进行。")),
                    _ => Err(io::Error::last_os_error()),
                }
            }
        }
    }
    impl Drop for StartupLock {
        fn drop(&mut self) { unsafe { ReleaseMutex(self.0.as_raw_handle()); } }
    }

    pub(super) fn bot_modules_loaded(pid: u32) -> bool {
        unsafe {
            let raw = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, pid);
            if raw == INVALID_HANDLE_VALUE { return false; }
            let handle = OwnedHandle::from_raw_handle(raw);
            let mut entry: MODULEENTRY32W = zeroed();
            entry.dwSize = size_of::<MODULEENTRY32W>() as u32;
            let mut valid = Module32FirstW(handle.as_raw_handle(), &mut entry);
            let (mut framework, mut bots) = (false, false);
            while valid != 0 {
                let length = entry.szModule.iter().position(|&c| c == 0).unwrap_or(entry.szModule.len());
                let name = String::from_utf16_lossy(&entry.szModule[..length]);
                framework |= name.eq_ignore_ascii_case("counterstrikesharp.dll");
                bots |= name.eq_ignore_ascii_case("BotHider.dll");
                if framework && bots { return true; }
                valid = Module32NextW(handle.as_raw_handle(), &mut entry);
            }
            false
        }
    }
}

#[cfg(not(windows))]
mod platform {
    use std::{fs::File, io, path::Path};
    pub(crate) struct StartupLock(#[allow(dead_code)] File);
    impl StartupLock {
        pub(crate) fn acquire(root: &Path) -> io::Result<Self> {
            let file = File::options().create(true).truncate(false).write(true).open(root.join(".local-bot-start.lock"))?;
            file.try_lock().map_err(io::Error::from)?;
            Ok(Self(file))
        }
    }
    pub(super) fn bot_modules_loaded(_: u32) -> bool { false }
}

pub(crate) use platform::StartupLock;

#[derive(Clone, Copy)]
pub(crate) struct Client { pid: u32, started: u64, pub(crate) mode: Option<LaunchMode> }

pub(crate) fn client(root: &Path) -> Option<Client> {
    let executable = root.parent()?.join("bin/win64/cs2.exe").canonicalize().ok()?;
    let mut system = System::new();
    system.refresh_processes_specifics(ProcessesToUpdate::All, true, ProcessRefreshKind::nothing());
    let ids: Vec<_> = system.processes().values().filter(|p| p.name().eq_ignore_ascii_case("cs2.exe")).map(|p| p.pid()).collect();
    if ids.is_empty() { return None; }
    let fields = ProcessRefreshKind::nothing().with_exe(UpdateKind::Always).with_cmd(UpdateKind::Always);
    system.refresh_processes_specifics(ProcessesToUpdate::Some(&ids), true, fields);
    ids.iter().filter_map(|id| system.process(*id)).find_map(|p| {
        if p.exe()?.canonicalize().ok()? != executable
            || p.cmd().iter().any(|arg| arg.eq_ignore_ascii_case("-dedicated")) { return None; }
        let mode = (!p.cmd().is_empty()).then(|| {
            if p.cmd().iter().any(|arg| arg.eq_ignore_ascii_case("-insecure")) { LaunchMode::Bots } else { LaunchMode::Online }
        });
        Some(Client { pid: p.pid().as_u32(), started: p.start_time(), mode })
    })
}

fn wait_for_loading(root: &Path) {
    let deadline = Instant::now() + Duration::from_secs(180);
    let mut observed = None;
    while Instant::now() < deadline {
        match client(root) {
            Some(p) => {
                let id = (p.pid, p.started);
                if observed.is_some_and(|last| last != id) || p.mode == Some(LaunchMode::Online)
                    || platform::bot_modules_loaded(p.pid) { return; }
                observed = Some(id);
            }
            None if observed.is_some() => return,
            None => {}
        }
        std::thread::sleep(Duration::from_millis(450));
    }
}

fn restore(root: &Path, files: &BotSessionFiles) -> io::Result<()> {
    let mut deadline = Instant::now() + Duration::from_secs(30);
    loop {
        match files.restore(root) {
            Ok(()) => return Ok(()),
            Err(e) if matches!(e.kind(), io::ErrorKind::PermissionDenied | io::ErrorKind::WouldBlock) || matches!(e.raw_os_error(), Some(32 | 33)) => {
                if client(root).is_some() { deadline = Instant::now() + Duration::from_secs(30); }
                if Instant::now() >= deadline { return Err(e); }
                std::thread::sleep(Duration::from_millis(500));
            }
            Err(e) => return Err(e),
        }
    }
}

// The worker owns the switch from before the mount until after restoration. Closing the
// panel cannot strand the mounts. The parent only waits for Steam to accept the launch request.
pub(crate) fn request(root: &Path, steam: &Path, map: Option<&str>) -> io::Result<()> {
    let mut command = Command::new(std::env::current_exe()?);
    command.arg("--launch-local-bot-session").arg(root).arg(steam);
    if let Some(map) = map { command.arg(map); }
    let mut worker = command.stdout(Stdio::piped()).spawn()?;
    let mut reply = String::new();
    BufReader::new(worker.stdout.take().unwrap()).read_line(&mut reply)?;
    match reply.trim_end() {
        "STARTED" => Ok(()),
        "" => Err(io::Error::other("人机启动器未能启动。")),
        message => Err(io::Error::other(message.to_owned())),
    }
}

pub fn run(root: &Path, steam: &Path, map: Option<&str>) {
    let (arguments, _) = match super::local_match_request(map) { Ok(v) => v, Err(e) => { println!("{}", e.detail); return; } };
    let _lock = match StartupLock::acquire(root) { Ok(lock) => lock, Err(e) => { println!("{e}"); return; } };
    if client(root).is_some() { println!("请先退出当前 CS2。"); return; }
    let files = match apply_launch_mode(root, LaunchMode::Bots) { Ok(files) => files, Err(e) => { println!("{e}"); return; } };
    if let Err(e) = Command::new(steam).args(arguments).stdout(Stdio::null()).spawn() {
        let message = match restore(root, &files) {
            Ok(()) => e.to_string(),
            Err(restore_error) => format!("{e}. 恢复普通配置时出现错误 {restore_error}"),
        };
        let _ = writeln!(io::stdout().lock(), "{message}");
        return;
    }
    // The caller may close the panel at any time, including before reading this acknowledgement.
    let _ = writeln!(io::stdout().lock(), "STARTED");
    let _ = io::stdout().flush();
    wait_for_loading(root);
    if let Err(e) = restore(root, &files) {
        let _ = std::fs::write(root.join("backup/local-bot-restore-error.txt"), e.to_string());
    }
}
