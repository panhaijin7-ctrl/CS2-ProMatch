use std::fs;
use std::io;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};

pub(crate) type ModeResult<T> = std::result::Result<T, String>;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum LaunchMode {
    Online,
    Bots,
}

impl LaunchMode {
    pub(crate) fn parse(value: Option<&str>) -> ModeResult<Self> {
        match value {
            Some("online") => Ok(Self::Online),
            Some("bots") => Ok(Self::Bots),
            _ => Err("Select a valid game mode before launching CS2".into()),
        }
    }

    pub(crate) fn insecure(self) -> bool {
        self == Self::Bots
    }
}

pub(crate) fn contains_metamod_search_path(bytes: &[u8]) -> bool {
    String::from_utf8_lossy(bytes)
        .lines().any(|line| game_path_value(line).is_some_and(|value| value.eq_ignore_ascii_case("csgo/addons/metamod")))
}

fn game_path_value(line: &str) -> Option<&str> {
    let content = line.split_once("//").map_or(line, |(content, _)| content);
    let mut fields = content.split_whitespace();
    if !fields.next()?.eq_ignore_ascii_case("game") {
        return None;
    }
    let value = fields.next()?;
    if fields.next().is_some() {
        return None;
    }
    Some(value)
}

fn rewrite_gameinfo(bytes: &[u8], include_metamod: bool) -> ModeResult<Vec<u8>> {
    let text = std::str::from_utf8(bytes)
        .map_err(|error| format!("gameinfo.gi is not valid UTF-8: {error}"))?;
    let newline = if text.contains("\r\n") { "\r\n" } else { "\n" };
    let mut output = String::with_capacity(text.len() + 80);
    let mut inserted = false;

    for line in text.split_inclusive('\n') {
        if game_path_value(line)
            .is_some_and(|value| {
                value.eq_ignore_ascii_case("csgo/addons/metamod")
                    || value.eq_ignore_ascii_case("csgo/overrides/botprofile.vpk")
            })
        {
            continue;
        }
        if include_metamod
            && !inserted
            && game_path_value(line).is_some_and(|value| value.eq_ignore_ascii_case("csgo"))
        {
            let indent: String = line.chars().take_while(|ch| ch.is_whitespace()).collect();
            output.push_str(&format!("{indent}Game\tcsgo/overrides/botprofile.vpk{newline}{indent}Game\tcsgo/addons/metamod{newline}"));
            inserted = true;
        }
        output.push_str(line);
    }

    if include_metamod && !inserted {
        return Err("gameinfo.gi has no primary 'Game csgo' SearchPath".into());
    }

    Ok(output.into_bytes())
}

pub(crate) fn replace_file(path: &Path, expected: Option<&[u8]>, data: &[u8]) -> io::Result<()> {
    static SEQUENCE: AtomicU64 = AtomicU64::new(0);
    if fs::read(path).ok().as_deref() == Some(data) { return Ok(()); }
    let tmp = path.with_extension(format!("{}.{}.tmp", std::process::id(), SEQUENCE.fetch_add(1, Ordering::Relaxed)));
    let result = (|| {
        fs::write(&tmp, data)?;
        if let Some(old) = expected {
            if fs::read(path)? != old { return Err(io::Error::new(io::ErrorKind::WouldBlock, format!("File changed during update: {}", path.display()))); }
        }
        fs::rename(&tmp, path)
    })();
    if result.is_err() { let _ = fs::remove_file(tmp); }
    result
}

pub(crate) fn apply_launch_mode(root: &Path, mode: LaunchMode) -> ModeResult<BotSessionFiles> {
    let destination = root.join("gameinfo.gi");
    if !destination.is_file() {
        return Err(format!(
            "Current CS2 gameinfo.gi is missing: {}",
            destination.display()
        ));
    }

    let active = fs::read(&destination).map_err(|error| error.to_string())?;
    let online = rewrite_gameinfo(&active, false)?;
    let bots = rewrite_gameinfo(&online, true)?;
    let online_backup = root.join("backup/Online/gameinfo.gi");
    let bots_backup = root.join("backup/WithBots/gameinfo.gi");
    if let Some(parent) = online_backup.parent() {
        fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    if let Some(parent) = bots_backup.parent() {
        fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    replace_file(&online_backup, None, &online).map_err(|error| error.to_string())?;
    replace_file(&bots_backup, None, &bots).map_err(|error| error.to_string())?;

    let expected = if mode == LaunchMode::Online {
        &online
    } else {
        &bots
    };
    replace_file(&destination, Some(&active), expected).map_err(|error| error.to_string())?;
    Ok(BotSessionFiles { bots, online })
}

#[derive(Debug)]
pub(crate) struct BotSessionFiles {
    bots: Vec<u8>,
    online: Vec<u8>,
}

impl BotSessionFiles {
    pub(crate) fn restore(&self, root: &Path) -> io::Result<()> {
        let path = root.join("gameinfo.gi");
        let active = fs::read(&path)?;
        if active == self.bots {
            replace_file(&path, Some(&active), &self.online)
        } else {
            // Keep any unrelated Steam update made while this session held the startup lock.
            let cleaned = rewrite_gameinfo(&active, false).map_err(io::Error::other)?;
            replace_file(&path, Some(&active), &cleaned)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn test_root() -> PathBuf {
        std::env::temp_dir().join(format!(
            "cs2bi-plus-mode-files-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ))
    }

    #[test]
    fn launch_modes_refresh_stale_backups_from_the_current_gameinfo() {
        let root = test_root();
        fs::create_dir_all(root.join("backup/Online")).unwrap();
        fs::create_dir_all(root.join("backup/WithBots")).unwrap();
        let current = b"SearchPaths\r\n{\r\n\tGame\tcsgo\r\n}\r\nNewDepotSetting\t1\r\n";
        let stale_online = b"SearchPaths\r\n{\r\n\tGame\tcsgo\r\n}\r\n";
        let stale_bots = b"SearchPaths\r\n{\r\n\tGame\tcsgo/addons/metamod\r\n\tGame\tcsgo\r\n}\r\n";
        fs::write(root.join("gameinfo.gi"), current).unwrap();
        fs::write(root.join("backup/Online/gameinfo.gi"), stale_online).unwrap();
        fs::write(root.join("backup/WithBots/gameinfo.gi"), stale_bots).unwrap();

        apply_launch_mode(&root, LaunchMode::Bots).unwrap();
        let bots = fs::read_to_string(root.join("gameinfo.gi")).unwrap();
        assert!(bots.contains("NewDepotSetting"));
        assert!(bots.to_ascii_lowercase().contains("csgo/addons/metamod"));
        assert!(bots.contains("\tGame\tcsgo/overrides/botprofile.vpk\r\n\tGame\tcsgo/addons/metamod\r\n\tGame\tcsgo\r\n"));
        apply_launch_mode(&root, LaunchMode::Bots).unwrap();
        assert_eq!(fs::read_to_string(root.join("gameinfo.gi")).unwrap(), bots);

        apply_launch_mode(&root, LaunchMode::Online).unwrap();
        let online = fs::read_to_string(root.join("gameinfo.gi")).unwrap();
        assert!(online.contains("NewDepotSetting"));
        assert!(!online.to_ascii_lowercase().contains("csgo/addons/metamod"));
        assert!(!online.to_ascii_lowercase().contains("csgo/overrides/botprofile.vpk"));
        assert_eq!(fs::read(root.join("backup/Online/gameinfo.gi")).unwrap(), current);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn online_mode_removes_only_the_metamod_search_path() {
        let root = test_root();
        fs::create_dir_all(&root).unwrap();
        let bots = b"SearchPaths\n{\n\tGame csgo/addons/metamod\n\tGame csgo\n}\nCurrentSetting 1\n";
        fs::write(root.join("gameinfo.gi"), bots).unwrap();

        apply_launch_mode(&root, LaunchMode::Online).unwrap();
        let online = fs::read_to_string(root.join("gameinfo.gi")).unwrap();
        assert!(!online.contains("csgo/addons/metamod"));
        assert!(online.contains("CurrentSetting 1"));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn bot_mode_requires_the_primary_csgo_search_path() {
        let root = test_root();
        fs::create_dir_all(&root).unwrap();
        fs::write(root.join("gameinfo.gi"), "SearchPaths\n{\nGame core\n}\n").unwrap();

        let error = apply_launch_mode(&root, LaunchMode::Bots).unwrap_err();
        assert!(error.contains("no primary 'Game csgo'"));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn ending_a_bot_session_restores_online_and_respects_newer_files() {
        let root = test_root();
        fs::create_dir_all(&root).unwrap();
        let online = b"SearchPaths\r\n{\r\n\tGame csgo\r\n}\r\n";
        fs::write(root.join("gameinfo.gi"), online).unwrap();
        apply_launch_mode(&root, LaunchMode::Bots).unwrap().restore(&root).unwrap();
        assert_eq!(fs::read(root.join("gameinfo.gi")).unwrap(), online);
        let session = apply_launch_mode(&root, LaunchMode::Bots).unwrap();
        fs::write(root.join("gameinfo.gi"), b"game updated").unwrap();
        session.restore(&root).unwrap();
        assert_eq!(fs::read(root.join("gameinfo.gi")).unwrap(), b"game updated");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn steam_edits_during_a_session_survive_mount_cleanup() {
        let root = test_root();
        fs::create_dir_all(&root).unwrap();
        let path = root.join("gameinfo.gi");
        let normal = "SearchPaths\r\n{\n\tGame csgo\r\n}\n";
        fs::write(&path, normal).unwrap();
        let session = apply_launch_mode(&root, LaunchMode::Bots).unwrap();
        let updated = fs::read_to_string(&path).unwrap() + "NewSetting 1\n";
        fs::write(&path, updated).unwrap();
        session.restore(&root).unwrap();
        assert_eq!(fs::read_to_string(&path).unwrap(), format!("{normal}NewSetting 1\n"));
        fs::remove_dir_all(root).unwrap();
    }
}
