use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use sysinfo::{ProcessesToUpdate, System};
use tauri::{AppHandle, Manager};

mod mode_files;
mod bot_session;
mod bot_controls;
mod pro_match;
pub use bot_session::run as run_local_bot_session;
use mode_files::{apply_launch_mode, contains_metamod_search_path, LaunchMode};

type Result<T> = std::result::Result<T, AppError>;

#[derive(Debug, Serialize)]
struct AppError {
    code: &'static str,
    category: &'static str,
    detail: String,
}

impl AppError {
    fn io(detail: impl Into<String>) -> Self {
        Self { code: "E1001", category: "filesystem", detail: detail.into() }
    }
    fn invalid(detail: impl Into<String>) -> Self {
        Self { code: "E1002", category: "validation", detail: detail.into() }
    }
}

impl From<std::io::Error> for AppError {
    fn from(value: std::io::Error) -> Self { Self::io(value.to_string()) }
}

impl From<serde_json::Error> for AppError {
    fn from(value: serde_json::Error) -> Self { Self::invalid(value.to_string()) }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
struct BotItems {
    skins: bool,
    profiles: bool,
    agents: bool,
    music: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
struct AppConfig {
    language: Option<String>,
    difficulty: Option<String>,
    mode: Option<String>,
    insecure: bool,
    bot_items: BotItems,
    aim: Option<String>,
    nades: Option<String>,
    drop_knife_bind: String,
    drop_knife_subclasses: Vec<u16>,
    csgo_path: Option<String>,
    first_run_done: bool,
    #[serde(default)]
    cosmetics_enabled_before_online: Option<bool>,
}

impl Default for AppConfig {
    fn default() -> Self {
        Self {
            language: Some("schinese".into()), difficulty: Some("Medium".into()),
            mode: Some("bots".into()), insecure: true, bot_items: BotItems::default(),
            aim: Some("mixed".into()), nades: Some("normal".into()),
            drop_knife_bind: "\\".into(), drop_knife_subclasses: vec![],
            csgo_path: None, first_run_done: false,
            cosmetics_enabled_before_online: None,
        }
    }
}

#[derive(Serialize)]
struct DirectoryInfo { candidates: Vec<String>, selected: Option<String>, valid: bool, needs_choice: bool, steam_found: bool }
#[derive(Serialize)]
struct FilesReport { ok: bool, total: usize, present: usize, missing: Vec<String>, misplaced: Option<String> }
#[derive(Serialize)]
struct DifficultyInfo { current: Option<String>, selected: Option<String>, available: Vec<String>, active_present: bool, cs2_running: bool }
#[derive(Serialize)]
struct ModeInfo { current: Option<String>, selected: Option<String>, online_present: bool, bots_present: bool, insecure: bool, user_count: u32, cs2_running: bool, pending: bool }
#[derive(Serialize)]
struct LaunchResult { options: String, insecure: bool }
#[derive(Serialize)]
struct BotItemsState { skins: bool, profiles: bool, agents: bool, music: bool, cfg_present: bool, cs2_running: bool }
#[derive(Serialize)]
struct PresetsState { aim: Option<String>, nades: Option<String>, cfg_present: bool, cs2_running: bool }
#[derive(Serialize)]
struct DropKnivesState { bind_key: String, selected: Vec<u16>, cfg_present: bool, cs2_running: bool }

#[derive(Clone, Debug, Serialize, Deserialize)]
struct KnifePreset {
    paint: i32,
    seed: i32,
    wear: f32,
    name_tag: String,
    stattrak_enabled: bool,
    stattrak_count: i32,
    #[serde(default)]
    souvenir_enabled: bool,
}

const DEFAULT_GLOVE_DEFINDEX: u16 = 5030;
const DEFAULT_GLOVE_PAINT: i32 = 10048;
const DEFAULT_GLOVE_WEAR: f32 = 0.01;

#[derive(Clone, Debug, Serialize, Deserialize)]
struct GlovePreset {
    enabled: bool,
    defindex: u16,
    paint: i32,
    seed: i32,
    wear: f32,
}

impl Default for GlovePreset {
    fn default() -> Self {
        Self {
            enabled: false,
            defindex: DEFAULT_GLOVE_DEFINDEX,
            paint: DEFAULT_GLOVE_PAINT,
            seed: 0,
            wear: DEFAULT_GLOVE_WEAR,
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
struct KnifeCustomizerConfig {
    enabled: bool,
    apply_to_human_players: bool,
    apply_on_pickup: bool,
    default_knife_defindex: u16,
    presets: BTreeMap<String, KnifePreset>,
    #[serde(default)]
    gun_presets: BTreeMap<String, KnifePreset>,
    #[serde(default)]
    music_kit_id: i32,
    #[serde(default)]
    glove: GlovePreset,
}

impl Default for KnifeCustomizerConfig {
    fn default() -> Self {
        Self { enabled: false, apply_to_human_players: true,
            apply_on_pickup: true, default_knife_defindex: 0, presets: BTreeMap::new(),
            gun_presets: BTreeMap::new(),
            music_kit_id: 0,
            glove: GlovePreset::default() }
    }
}

#[derive(Serialize)]
struct KnifeCustomizerState { plugin_present: bool, config_present: bool, cs2_running: bool, config: KnifeCustomizerConfig }

fn config_path(app: &AppHandle) -> Result<PathBuf> {
    let dir = app.path().app_config_dir().map_err(|e| AppError::io(e.to_string()))?;
    fs::create_dir_all(&dir)?;
    Ok(dir.join("config.json"))
}

fn read_config(app: &AppHandle) -> Result<AppConfig> {
    let path = config_path(app)?;
    if !path.exists() { return Ok(AppConfig::default()); }
    Ok(serde_json::from_str(&fs::read_to_string(path)?)?)
}

fn write_json_atomic<T: Serialize>(path: &Path, value: &T) -> Result<()> {
    if let Some(parent) = path.parent() { fs::create_dir_all(parent)?; }
    mode_files::replace_file(path, None, &serde_json::to_vec_pretty(value)?)?;
    Ok(())
}

fn write_config(app: &AppHandle, config: &AppConfig) -> Result<()> { write_json_atomic(&config_path(app)?, config) }

fn cs2_running() -> bool {
    let mut system = System::new();
    system.refresh_processes(ProcessesToUpdate::All, true);
    system.processes().values().any(|p| p.name().eq_ignore_ascii_case("cs2.exe"))
}

fn valid_csgo(path: &Path) -> bool { path.join("gameinfo.gi").is_file() && path.join("cfg").is_dir() }
fn csgo_path(raw: &str) -> Result<PathBuf> {
    let path = PathBuf::from(raw);
    if !valid_csgo(&path) { return Err(AppError::invalid(format!("Not a CS2 game/csgo directory: {raw}"))); }
    Ok(path)
}

fn cfg_paths(csgo: &Path) -> [PathBuf; 2] {
    [csgo.join("cfg/my_bot_normal_config.cfg"), csgo.join("cfg/my_bot_ffa_config.cfg")]
}

fn replace_cfg_command(text: &str, command: &str, replacement: &str) -> String {
    let mut found = false;
    let mut lines = Vec::new();
    for line in text.lines() {
        if line.trim_start().strip_prefix(command).is_some_and(|rest| rest.is_empty() || rest.starts_with(char::is_whitespace)) {
            if !found { lines.push(replacement.to_string()); found = true; }
        } else { lines.push(line.to_string()); }
    }
    if !found { lines.push(replacement.to_string()); }
    let newline = if text.contains("\r\n") { "\r\n" } else { "\n" };
    lines.join(newline) + newline
}

#[tauri::command]
fn get_config(app: AppHandle) -> Result<AppConfig> { read_config(&app) }

#[tauri::command]
fn save_config(app: AppHandle, language: Option<String>, first_run_done: Option<bool>) -> Result<AppConfig> {
    let mut config = read_config(&app)?;
    if let Some(value) = language { config.language = Some(value); }
    if let Some(value) = first_run_done { config.first_run_done = value; }
    write_config(&app, &config)?;
    Ok(config)
}

#[tauri::command]
fn detect_directories(app: AppHandle) -> Result<DirectoryInfo> {
    let mut config = read_config(&app)?;
    let mut candidates = Vec::new();
    if let Some(path) = &config.csgo_path { if valid_csgo(Path::new(path)) { candidates.push(path.clone()); } }
    for drive in ['C', 'D', 'E', 'F', 'G'] {
        let path = format!(r"{}:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game\csgo", drive);
        if valid_csgo(Path::new(&path)) && !candidates.contains(&path) { candidates.push(path); }
    }
    let selected = config.csgo_path.clone().filter(|p| valid_csgo(Path::new(p))).or_else(|| candidates.first().cloned());
    if selected.is_some() && config.csgo_path != selected {
        config.csgo_path = selected.clone();
        write_config(&app, &config)?;
    }
    Ok(DirectoryInfo { valid: selected.is_some(), needs_choice: candidates.len() > 1 && selected.is_none(), steam_found: !candidates.is_empty(), candidates, selected })
}

#[tauri::command]
fn select_directory(app: AppHandle, path: String) -> Result<DirectoryInfo> {
    csgo_path(&path)?;
    let mut config = read_config(&app)?;
    config.csgo_path = Some(path);
    write_config(&app, &config)?;
    detect_directories(app)
}

#[tauri::command]
fn cleanup_backups(_csgo: String) -> u32 { 0 }

#[tauri::command]
fn validate_files(csgo: String) -> Result<FilesReport> {
    let root = csgo_path(&csgo)?;
    let required = ["gameinfo.gi", "cfg/my_bot_normal_config.cfg", "cfg/my_bot_ffa_config.cfg",
        "addons/counterstrikesharp/plugins/BotAI/BotAI.dll", "addons/counterstrikesharp/plugins/BotRandomizer/BotRandomizer.dll"];
    let missing: Vec<String> = required.iter().filter(|p| !root.join(p).is_file()).map(|p| p.to_string()).collect();
    Ok(FilesReport { ok: missing.is_empty(), total: required.len(), present: required.len() - missing.len(), missing, misplaced: None })
}

fn same_file(a: &Path, b: &Path) -> bool { fs::read(a).ok().zip(fs::read(b).ok()).is_some_and(|(a,b)| a == b) }

#[tauri::command]
fn get_difficulty(app: AppHandle, csgo: String) -> Result<DifficultyInfo> {
    let root = csgo_path(&csgo)?;
    let active = root.join("overrides/botprofile.vpk");
    let current = ["Low", "Medium", "High"].iter().find(|name| same_file(&active, &root.join(format!("overrides/{name}/botprofile.vpk")))).map(|s| s.to_string());
    let selected = read_config(&app)?.difficulty;
    Ok(DifficultyInfo { current, selected, available: vec!["Low".into(), "Medium".into(), "High".into()], active_present: active.is_file(), cs2_running: bot_session::client(&root).is_some() })
}

fn apply_difficulty(root: &Path, level: &str, defer: bool) -> Result<()> {
    if !["Low", "Medium", "High"].contains(&level) { return Err(AppError::invalid("Unknown difficulty")); }
    let desired = fs::read(root.join(format!("overrides/{level}/botprofile.vpk")))?;
    if !defer { mode_files::replace_file(&root.join("overrides/botprofile.vpk"), None, &desired)?; }
    Ok(())
}

#[tauri::command]
fn set_difficulty(app: AppHandle, csgo: String, level: String) -> Result<DifficultyInfo> {
    let root = csgo_path(&csgo)?;
    apply_difficulty(&root, &level, bot_session::client(&root).is_some())?;
    let mut config = read_config(&app)?;
    config.difficulty = Some(level);
    write_config(&app, &config)?;
    get_difficulty(app, csgo)
}

#[tauri::command]
fn get_mode(app: AppHandle, csgo: String) -> Result<ModeInfo> {
    let root = csgo_path(&csgo)?;
    let gameinfo = root.join("gameinfo.gi");
    let online_present = root.join("backup/Online/gameinfo.gi").is_file();
    let bots_present = root.join("backup/WithBots/gameinfo.gi").is_file();
    let current = fs::read(&gameinfo).ok().map(|bytes| {
        if contains_metamod_search_path(&bytes) { "bots".into() } else { "online".into() }
    });
    let config = read_config(&app)?;
    let client = bot_session::client(&root);
    let selected_mode = LaunchMode::parse(config.mode.as_deref()).ok();
    let pending = client.and_then(|p| p.mode).is_some_and(|active| Some(active) != selected_mode);
    Ok(ModeInfo { pending, current, selected: config.mode, online_present, bots_present, insecure: config.insecure, user_count: 1, cs2_running: client.is_some() })
}

#[tauri::command]
fn set_mode(app: AppHandle, csgo: String, mode: String) -> Result<ModeInfo> {
    let root = csgo_path(&csgo)?;
    let _lock = bot_session::StartupLock::acquire(&root)?;
    if bot_session::client(&root).is_some() {
        return Err(AppError::invalid("Close CS2 before switching between normal matchmaking and enhanced bots"));
    }
    let launch_mode = LaunchMode::parse(Some(&mode)).map_err(AppError::invalid)?;
    // Selecting bots records a preference. Steam's ordinary launch stays ready until a bot launch starts.
    apply_launch_mode(&root, LaunchMode::Online).map_err(AppError::invalid)?;
    let mut config = read_config(&app)?;
    if launch_mode == LaunchMode::Online {
        enter_online_safety(&root, &mut config)?;
    } else {
        leave_online_safety(&root, &mut config)?;
    }
    config.mode = Some(mode.clone()); config.insecure = launch_mode.insecure();
    write_config(&app, &config)?;
    get_mode(app, csgo)
}

#[tauri::command]
fn reconcile_launch_options() -> u32 { 0 }

fn find_steam_executable() -> Result<PathBuf> {
    let mut system = System::new();
    system.refresh_processes(ProcessesToUpdate::All, true);
    if let Some(path) = system.processes().values()
        .find(|process| process.name().eq_ignore_ascii_case("steam.exe"))
        .and_then(|process| process.exe())
        .filter(|path| path.is_file())
    {
        return Ok(path.to_path_buf());
    }

    let mut candidates = Vec::new();
    for variable in ["ProgramFiles(x86)", "ProgramFiles"] {
        if let Some(root) = std::env::var_os(variable) {
            candidates.push(PathBuf::from(root).join("Steam/Steam.exe"));
        }
    }
    candidates.push(PathBuf::from(r"C:\Program Files (x86)\Steam\Steam.exe"));

    candidates.into_iter().find(|path| path.is_file())
        .ok_or_else(|| AppError::invalid("Steam.exe was not found. Start Steam, then try again"))
}

fn launch_request(mode: LaunchMode) -> (Vec<&'static str>, String) {
    if mode.insecure() {
        (
            vec!["-applaunch", "730", "-insecure", "-console", "-condebug", "+exec", "local_match_controls.cfg"],
            "-insecure -console -condebug +exec local_match_controls.cfg".into(),
        )
    } else {
        (vec!["-applaunch", "730"], String::new())
    }
}

#[derive(Serialize)]
struct LocalIglStatus {
    enabled: bool,
    running: bool,
    strata_running: bool,
    ollama_running: bool,
    ollama_7b_loaded: bool,
    preset: String,
    model: String,
}

fn igl_config_path(csgo: &Path) -> PathBuf {
    csgo.join("addons").join("counterstrikesharp").join("plugins").join("MatchCalls").join("ai_igl.json")
}

// Read one atomically published, bounded snapshot. This command never
// contacts the model, launches CS2 or touches the player's configuration.
fn read_match_report(path: &Path) -> Result<Option<serde_json::Value>> {
    use std::io::Read;
    let file = match fs::File::open(path) {
        Ok(f) => f,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(AppError::io(e.to_string())),
    };
    let mut bytes = Vec::new();
    let limit = 1024 * 1024;
    file.take(limit + 1).read_to_end(&mut bytes).map_err(|e| AppError::io(e.to_string()))?;
    if bytes.len() as u64 > limit {
        return Err(AppError::invalid("回合记录过大"));
    }
    let mut report: serde_json::Value = serde_json::from_slice(&bytes)
        .map_err(|_| AppError::invalid("回合记录不完整"))?;
    let round = report["round"].as_u64().filter(|n| *n > 0);
    let done = report["completed"].as_bool();
    if report["version"] != 1 || round.is_none() || done.is_none() ||
        !report["rows"].is_array() || !report["history"].is_array() {
        return Err(AppError::invalid("回合记录版本不匹配"));
    }
    let current = round.unwrap();
    let finished = done.unwrap();
    let mine = report["side"].as_u64().filter(|n| matches!(n, 2 | 3));
    if let Some(rows) = report["rows"].as_array_mut() {
        rows.retain(|v| finished || (mine.is_some() && v["side"].as_u64() == mine));
    }
    if let Some(history) = report["history"].as_array_mut() {
        history.retain(|v| matches!(v["winner"].as_u64(), Some(2 | 3)) &&
            v["round"].as_u64().is_some_and(|n| n > 0 && (n < current || (finished && n == current))));
    }
    Ok(Some(report))
}

#[tauri::command]
fn get_match_report(csgo: String) -> Result<Option<serde_json::Value>> {
    let path = igl_config_path(&csgo_path(&csgo)?).with_file_name("match_report.json");
    read_match_report(&path)
}

#[cfg(test)]
mod match_report_tests {
    use super::*;
    #[test]
    fn report_reader_keeps_only_visible_rows_and_finished_history() {
        let path = std::env::temp_dir().join(format!("cs2-report-{}-{}.json", std::process::id(),
            std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos()));
        assert!(read_match_report(&path).unwrap().is_none());
        for (side, done, rows, history) in [(0,false,0,1), (2,false,1,1), (3,false,1,1), (0,true,2,2)] {
            let body = serde_json::json!({"version":1, "round":2, "side":side, "completed":done,
                "rows":[{"side":2},{"side":3}],
                "history":[{"round":1,"winner":2},{"round":2,"winner":3},{"round":3,"winner":3}]});
            fs::write(&path, body.to_string()).unwrap();
            let result = read_match_report(&path).unwrap().unwrap();
            assert_eq!(result["rows"].as_array().unwrap().len(),rows);
            assert_eq!(result["history"].as_array().unwrap().len(),history);
            if rows==1 {assert_eq!(result["rows"][0]["side"],side);}
        }
        fs::write(&path,"{").unwrap();
        assert!(read_match_report(&path).is_err());
        fs::write(&path,"{}").unwrap();
        assert!(read_match_report(&path).is_err());
        fs::write(&path,vec![b' ';1_048_577]).unwrap();
        assert!(read_match_report(&path).is_err());
        fs::remove_file(&path).unwrap();
    }
}

fn port_is_listening(port: u16) -> bool {
    let addr: std::net::SocketAddr = format!("127.0.0.1:{port}").parse().unwrap();
    std::net::TcpStream::connect_timeout(&addr, std::time::Duration::from_millis(160)).is_ok()
}

fn read_igl_status(csgo: &Path) -> LocalIglStatus {
    let path = igl_config_path(csgo);
    let mut enabled = true;
    let mut model = "qwen4-35b-a3b".to_string();
    let mut endpoint = "http://127.0.0.1:18080/v1/chat/completions".to_string();
    if let Ok(raw) = fs::read_to_string(&path) {
        let trimmed = raw.trim_start_matches('\u{feff}');
        if let Ok(val) = serde_json::from_str::<serde_json::Value>(trimmed) {
            if let Some(e) = val.get("enabled").and_then(|v| v.as_bool()) { enabled = e; }
            if let Some(m) = val.get("model").and_then(|v| v.as_str()) { model = m.to_string(); }
            if let Some(ep) = val.get("endpoint").and_then(|v| v.as_str()) { endpoint = ep.to_string(); }
        }
    }
    let strata_running = port_is_listening(18080);
    let ollama_running = port_is_listening(11434);
    let ollama_7b_loaded = ollama_models("/api/ps").iter().any(|m| m == "qwen2.5:7b");
    let preset = if !enabled {
        "rules_only".to_string()
    } else if endpoint.contains(":18080") {
        "strata_qwen4".to_string()
    } else if endpoint.contains(":11434") {
        "ollama_7b".to_string()
    } else {
        "custom".to_string()
    };
    let running = match preset.as_str() {
        "strata_qwen4" => strata_running || ollama_running,
        "ollama_7b" => ollama_7b_loaded,
        "rules_only" => true,
        _ => strata_running || ollama_running,
    };
    LocalIglStatus { enabled, running, strata_running, ollama_running, ollama_7b_loaded, preset, model }
}

#[tauri::command]
fn get_local_igl_status(csgo: String) -> Result<LocalIglStatus> {
    Ok(read_igl_status(&csgo_path(&csgo)?))
}

#[tauri::command]
fn set_local_igl_enabled(csgo: String, enabled: bool) -> Result<LocalIglStatus> {
    let root = csgo_path(&csgo)?;
    let path = igl_config_path(&root);
    let mut val = fs::read_to_string(&path)
        .ok()
        .and_then(|s| serde_json::from_str::<serde_json::Value>(s.trim_start_matches('\u{feff}')).ok())
        .unwrap_or_else(|| serde_json::json!({
            "enabled": enabled,
            "endpoint": "http://127.0.0.1:18080/v1/chat/completions",
            "model": "qwen4-35b-a3b",
            "timeoutMs": 6500,
            "sides": "both",
            "midRoundCalls": true,
            "chatCallouts": true
        }));
    if let Some(obj) = val.as_object_mut() {
        obj.insert("enabled".into(), serde_json::Value::Bool(enabled));
    }
    if let Some(parent) = path.parent() { fs::create_dir_all(parent)?; }
    fs::write(&path, serde_json::to_string_pretty(&val)?)?;
    Ok(read_igl_status(&root))
}

#[tauri::command]
fn set_local_igl_preset(csgo: String, preset: String) -> Result<LocalIglStatus> {
    let root = csgo_path(&csgo)?;
    let path = igl_config_path(&root);
    let mut val = fs::read_to_string(&path)
        .ok()
        .and_then(|s| serde_json::from_str::<serde_json::Value>(s.trim_start_matches('\u{feff}')).ok())
        .unwrap_or_else(|| serde_json::json!({
            "enabled": true,
            "endpoint": "http://127.0.0.1:18080/v1/chat/completions",
            "model": "qwen4-35b-a3b",
            "timeoutMs": 6500,
            "sides": "both",
            "midRoundCalls": true,
            "chatCallouts": true
        }));
    if let Some(obj) = val.as_object_mut() {
        match preset.as_str() {
            "strata_qwen4" => {
                obj.insert("enabled".into(), serde_json::Value::Bool(true));
                obj.insert("endpoint".into(), serde_json::Value::String("http://127.0.0.1:18080/v1/chat/completions".into()));
                obj.insert("model".into(), serde_json::Value::String("qwen4-35b-a3b".into()));
                obj.insert("timeoutMs".into(), serde_json::json!(6500));
            }
            "ollama_7b" => {
                obj.insert("enabled".into(), serde_json::Value::Bool(true));
                obj.insert("endpoint".into(), serde_json::Value::String("http://127.0.0.1:11434/api/chat".into()));
                obj.insert("model".into(), serde_json::Value::String("qwen2.5:7b".into()));
                obj.insert("timeoutMs".into(), serde_json::json!(5500));
            }
            "rules_only" => {
                obj.insert("enabled".into(), serde_json::Value::Bool(false));
            }
            _ => return Err(AppError::invalid("未知的 AI 大脑档位")),
        }
    }
    if let Some(parent) = path.parent() { fs::create_dir_all(parent)?; }
    fs::write(&path, serde_json::to_string_pretty(&val)?)?;
    Ok(read_igl_status(&root))
}


fn ollama_request(path: &str, body: Option<&str>, timeout: u64) -> std::result::Result<serde_json::Value, String> {
    use std::io::{Read, Write};
    use std::net::{SocketAddr, TcpStream};
    use std::time::Duration;
    let addr: SocketAddr = "127.0.0.1:11434".parse().unwrap();
    let mut stream = TcpStream::connect_timeout(&addr, Duration::from_secs(2)).map_err(|e| e.to_string())?;
    stream.set_read_timeout(Some(Duration::from_secs(timeout))).map_err(|e| e.to_string())?;
    stream.set_write_timeout(Some(Duration::from_secs(3))).map_err(|e| e.to_string())?;
    let payload = body.unwrap_or("");
    let method = if body.is_some() { "POST" } else { "GET" };
    write!(stream, "{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:11434\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{payload}", payload.len()).map_err(|e| e.to_string())?;
    let mut response = String::new();
    stream.read_to_string(&mut response).map_err(|e| e.to_string())?;
    let (header, body) = response.split_once("\r\n\r\n").ok_or("Ollama 返回了无效响应")?;
    if !header.starts_with("HTTP/1.1 200") { return Err(format!("Ollama 请求失败: {header}")); }
    let json = if header.to_ascii_lowercase().contains("transfer-encoding: chunked") {
        let mut remaining = body.as_bytes();
        let mut decoded = Vec::new();
        loop {
            let end = remaining.windows(2).position(|w| w == b"\r\n").ok_or("无效的分块响应")?;
            let size_text = std::str::from_utf8(&remaining[..end]).map_err(|e| e.to_string())?;
            let size = usize::from_str_radix(size_text.split(';').next().unwrap_or(""), 16).map_err(|e| e.to_string())?;
            remaining = &remaining[end + 2..];
            if size == 0 { break; }
            if remaining.len() < size + 2 { return Err("分块响应不完整".into()); }
            decoded.extend_from_slice(&remaining[..size]);
            remaining = &remaining[size + 2..];
        }
        String::from_utf8(decoded).map_err(|e| e.to_string())?
    } else { body.to_string() };
    serde_json::from_str(&json).map_err(|e| e.to_string())
}

fn ollama_models(path: &str) -> Vec<String> {
    ollama_request(path, None, 2).ok()
        .and_then(|v| v.get("models").and_then(|m| m.as_array()).cloned())
        .unwrap_or_default().iter()
        .filter_map(|m| m.get("name").and_then(|n| n.as_str()).map(str::to_string)).collect()
}

// Optional local integrations. A public build has no machine-specific paths.
fn promatch_ai_home() -> Option<PathBuf> {
    std::env::var_os("PROMATCH_AI_HOME").map(PathBuf::from)
        .or_else(|| option_env!("PROMATCH_DEFAULT_AI_HOME").map(PathBuf::from))
        .filter(|p| p.is_absolute())
}

#[tauri::command]
async fn toggle_ollama_7b(csgo: String, on: bool) -> Result<String> {
    let root = csgo_path(&csgo)?;
    tauri::async_runtime::spawn_blocking(move || -> Result<String> {
        #[cfg(target_os = "windows")]
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        if on {
            if !port_is_listening(11434) {
                let executable = std::env::var_os("LOCALAPPDATA").map(PathBuf::from)
                    .ok_or_else(|| AppError::io("无法找到 Ollama 安装目录"))?
                    .join("Programs").join("Ollama").join("ollama.exe");
                if !executable.is_file() { return Err(AppError::io("未找到 Ollama，请检查安装")); }
                let mut cmd = Command::new(executable);
                cmd.arg("serve");
                if std::env::var_os("OLLAMA_MODELS").is_none() {
                    if let Some(models) = promatch_ai_home().map(|root| root.join("ollama-models")).filter(|p| p.is_dir()) {
                        cmd.env("OLLAMA_MODELS", models);
                    }
                }
                #[cfg(target_os = "windows")]
                cmd.creation_flags(CREATE_NO_WINDOW);
                cmd.spawn().map_err(|e| AppError::io(format!("启动 Ollama 失败: {e}")))?;
                for _ in 0..30 {
                    if port_is_listening(11434) { break; }
                    std::thread::sleep(std::time::Duration::from_millis(500));
                }
            }
            if !ollama_models("/api/tags").iter().any(|m| m == "qwen2.5:7b") {
                return Err(AppError::io("Ollama 未找到 qwen2.5:7b，请检查模型目录"));
            }
            let body = serde_json::json!({"model":"qwen2.5:7b","prompt":"","stream":false,"keep_alive":-1}).to_string();
            ollama_request("/api/generate", Some(&body), 120).map_err(AppError::io)?;
            Ok("7B 模型已加载".into())
        } else {
            let state = read_igl_status(&root);
            if state.preset == "ollama_7b" { set_local_igl_preset(root.to_string_lossy().into_owned(), "rules_only".into())?; }
            if state.ollama_running {
                let body = serde_json::json!({"model":"qwen2.5:7b","prompt":"","stream":false,"keep_alive":0}).to_string();
                ollama_request("/api/generate", Some(&body), 30).map_err(AppError::io)?;
            }
            Ok("7B 模型已卸载".into())
        }
    }).await.map_err(|e| AppError::io(format!("7B 操作失败: {e}")))?
}

#[tauri::command]
fn toggle_strata_engine(on: bool) -> Result<String> {
    #[cfg(target_os = "windows")]
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;

    let home = promatch_ai_home().ok_or_else(|| AppError::io("请先设置 PROMATCH_AI_HOME 指向本地模型工具目录"))?;
    if on {
        let script = home.join("prompt-forge").join("启动本地千问4服务.cmd");
        if !script.is_file() {
            return Err(AppError::io("未找到 prompt-forge 下的启动脚本"));
        }
        let mut cmd = Command::new("cmd.exe");
        cmd.args(["/d", "/c", &script.to_string_lossy()]);
        #[cfg(target_os = "windows")]
        cmd.creation_flags(CREATE_NO_WINDOW);
        cmd.spawn().map_err(|e| AppError::io(format!("启动千问 4 引擎失败: {e}")))?;
        Ok("正在启动本地千问 4 (35B) 引擎，约 15~45 秒就绪…".into())
    } else {
        let data = home.join("Strata");
        let strata = data.join("terminal/current/bin/strata.cmd");
        if !strata.is_file() { return Err(AppError::io("未找到 Strata 启动器")); }
        let mut cmd = Command::new("cmd.exe");
        cmd.args(["/d", "/c", &strata.to_string_lossy(), "launch", "--stop"])
            .env("STRATA_DATA_DIR", &data);
        #[cfg(target_os = "windows")]
        cmd.creation_flags(CREATE_NO_WINDOW);
        let _ = cmd.output();
        Ok("已发送停止信号，正在释放显存…".into())
    }
}

#[tauri::command]
fn open_prompt_forge() -> Result<String> {
    #[cfg(target_os = "windows")]
    use std::os::windows::process::CommandExt;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;

    if !port_is_listening(18741) {
        let home = promatch_ai_home().ok_or_else(|| AppError::io("请先设置 PROMATCH_AI_HOME 或自行启动本地服务"))?;
        let py = home.join("Strata/terminal/0.1.75.2/python/python.exe");
        let web = home.join("prompt-forge/web");
        let srv = web.join("server.py");
        if py.is_file() && srv.is_file() {
            let mut cmd = Command::new(py);
            cmd.arg(srv).current_dir(&web);
            #[cfg(target_os = "windows")]
            cmd.creation_flags(CREATE_NO_WINDOW);
            let _ = cmd.spawn();
            std::thread::sleep(std::time::Duration::from_millis(650));
        }
    }
    let _ = Command::new("cmd.exe")
        .args(["/d", "/c", "start", "", "http://localhost:18741/"])
        .spawn();
    Ok("opened".into())
}

#[tauri::command]
fn start_local_igl() -> Result<String> {
    toggle_strata_engine(true)
}

#[tauri::command]
fn launch_cs2(app: AppHandle) -> Result<LaunchResult> { launch_game(app, false) }
#[tauri::command]
fn launch_full_match(app: AppHandle) -> Result<LaunchResult> { launch_game(app, true) }
#[tauri::command]
fn get_pro_match(csgo: String) -> Result<pro_match::MatchSetup> { pro_match::load(&csgo_path(&csgo)?) }
#[tauri::command]
fn save_pro_match(csgo: String, selection: pro_match::Selection) -> Result<pro_match::Selection> {
    pro_match::save(&csgo_path(&csgo)?, selection)
}
fn local_match_request(map: Option<&str>) -> Result<(Vec<&'static str>, String)> {
    let (mut args, mut display) = launch_request(LaunchMode::Bots);
    if let Some(map) = map {
        let map = pro_match::map_id(map)?;
        args.extend(["-worldwide", "+game_type", "0", "+game_mode", "1", "+sv_skirmish_id", "0", "+map", map]);
        display = args[2..].join(" ");
    }
    Ok((args, display))
}
fn launch_game(app: AppHandle, full_match: bool) -> Result<LaunchResult> {
    let mut config = read_config(&app)?;
    let mode = if full_match { LaunchMode::Bots } else { LaunchMode::parse(config.mode.as_deref()).map_err(AppError::invalid)? };
    let configured_path = config.csgo_path.as_deref()
        .ok_or_else(|| AppError::invalid("Select the CS2 game/csgo directory before launching"))?;
    let root = csgo_path(configured_path)?;
    let map = if full_match { Some(pro_match::selected_map(&root)?) } else { None };
    let steam = find_steam_executable()?;
    let _lock = if mode == LaunchMode::Online { Some(bot_session::StartupLock::acquire(&root)?) } else { None };
    if bot_session::client(&root).is_some() {
        return Err(AppError::invalid("CS2 is already running. Close it before changing or launching a mode"));
    }

    if mode == LaunchMode::Online {
        apply_launch_mode(&root, LaunchMode::Online).map_err(AppError::invalid)?;
        enter_online_safety(&root, &mut config)?;
    } else {
        if let Some(level) = config.difficulty.as_deref() { apply_difficulty(&root, level, false)?; }
        bot_controls::write_client(&root, &config.drop_knife_bind, &config.drop_knife_subclasses)?;
        leave_online_safety(&root, &mut config)?;
    }

    if !full_match || config.mode.as_deref() == Some("bots") { config.insecure = mode.insecure(); }
    write_config(&app, &config)?;
    let (arguments, options) = if mode == LaunchMode::Bots { local_match_request(map)? } else { launch_request(mode) };
    if mode == LaunchMode::Bots {
        bot_session::request(&root, &steam, map)?;
    } else {
        Command::new(steam).args(arguments).spawn()?;
    }
    Ok(LaunchResult { options, insecure: mode.insecure() })
}

#[tauri::command]
fn reconcile_core_json(_csgo: String) -> Result<()> { Ok(()) }

#[tauri::command]
fn get_bot_items(app: AppHandle, csgo: String) -> Result<BotItemsState> {
    let root = csgo_path(&csgo)?;
    let b = read_config(&app)?.bot_items;
    Ok(BotItemsState { skins: b.skins, profiles: b.profiles, agents: b.agents, music: b.music,
        cfg_present: cfg_paths(&root).iter().all(|path| path.is_file()), cs2_running: cs2_running() })
}

fn bot_item_commands(text: &str, item: &str, on: bool) -> Result<String> {
    if item == "profiles" {
        let value = if on { "player" } else { "bot" };
        return Ok(replace_cfg_command(text, "bh_identity_mode", &format!("bh_identity_mode {value}")));
    }
    let targets: &[&str] = match item {
        "skins" => &["weapons", "knives", "gloves", "stickers", "charms"],
        "agents" => &["agents"], "music" => &["music"],
        _ => return Err(AppError::invalid("Unknown bot item"))
    };
    let mut result = text.to_owned();
    for name in targets {
        let cmd = format!("bot_randomizer github.com/ed0ard/CS2-Bot-Randomizer {name}");
        result = replace_cfg_command(&result, &cmd, &format!("{cmd} {}", u8::from(on)));
    }
    Ok(result)
}

#[tauri::command]
fn set_bot_item(app: AppHandle, csgo: String, item: String, on: bool) -> Result<BotItemsState> {
    let root = csgo_path(&csgo)?;
    let mut config = read_config(&app)?;
    match item.as_str() { "skins" => config.bot_items.skins = on, "profiles" => config.bot_items.profiles = on,
        "agents" => config.bot_items.agents = on, "music" => config.bot_items.music = on,
        _ => return Err(AppError::invalid("Unknown bot item")) }
    bot_controls::edit_cfgs(&root, |text| bot_item_commands(text, &item, on))?;
    write_config(&app, &config)?;
    get_bot_items(app, csgo)
}

fn match_aim_setting(text: &str) -> Option<String> {
    text.lines().filter_map(|line| {
        let mut words = line.split("//").next()?.split_whitespace();
        if words.next()? != "bot_aim" { return None; }
        let mode = words.next()?;
        ["pro", "head", "mixed", "body"].contains(&mode).then(|| mode.to_owned())
    }).last()
}

#[tauri::command]
fn get_presets(app: AppHandle, csgo: String) -> Result<PresetsState> {
    let root = csgo_path(&csgo)?;
    let config = read_config(&app)?;
    let aim = fs::read_to_string(root.join("cfg/my_bot_normal_config.cfg")).ok()
        .and_then(|text| match_aim_setting(&text)).or(config.aim);
    Ok(PresetsState { aim, nades: config.nades, cfg_present: cfg_paths(&root).iter().all(|p| p.is_file()), cs2_running: cs2_running() })
}

#[tauri::command]
fn set_aim(app: AppHandle, csgo: String, value: String) -> Result<PresetsState> {
    if !["pro", "head", "mixed", "body"].contains(&value.as_str()) { return Err(AppError::invalid("Unknown aim mode")); }
    let root = csgo_path(&csgo)?;
    bot_controls::edit_cfgs(&root, |text| Ok(replace_cfg_command(text, "bot_aim", &format!("bot_aim {value}"))))?;
    let mut config = read_config(&app)?; config.aim = Some(value); write_config(&app, &config)?;
    get_presets(app, csgo)
}

#[tauri::command]
fn set_nades(app: AppHandle, csgo: String, value: String) -> Result<PresetsState> {
    if !["max", "more", "normal", "off"].contains(&value.as_str()) { return Err(AppError::invalid("Unknown nade mode")); }
    let root = csgo_path(&csgo)?;
    bot_controls::edit_cfgs(&root, |text| Ok(replace_cfg_command(text, "bot_nades", &format!("bot_nades {value}"))))?;
    let mut config = read_config(&app)?; config.nades = Some(value); write_config(&app, &config)?;
    get_presets(app, csgo)
}

#[tauri::command]
fn get_drop_knives(app: AppHandle, csgo: String) -> Result<DropKnivesState> {
    let root = csgo_path(&csgo)?;
    let config = read_config(&app)?;
    Ok(DropKnivesState { bind_key: config.drop_knife_bind, selected: config.drop_knife_subclasses,
        cfg_present: cfg_paths(&root).iter().all(|p| p.is_file()), cs2_running: cs2_running() })
}

#[tauri::command]
fn set_drop_knives(app: AppHandle, csgo: String, bind_key: String, selected: Vec<u16>) -> Result<DropKnivesState> {
    let root = csgo_path(&csgo)?;
    let mut config = read_config(&app)?;
    bot_controls::save(&root, &config.drop_knife_bind, &bind_key, &selected)?;
    config.drop_knife_bind = bind_key;
    config.drop_knife_subclasses = selected;
    write_config(&app, &config)?;
    get_drop_knives(app, csgo)
}

fn knife_config_path(root: &Path) -> PathBuf {
    root.join("addons/counterstrikesharp/plugins/PlayerKnifeCustomizer/player_knife_presets.json")
}

fn gun_config_path(root: &Path) -> PathBuf {
    root.join("addons/counterstrikesharp/plugins/PlayerKnifeCustomizer/player_gun_presets.json")
}

fn normalize_knife_config(config: &mut KnifeCustomizerConfig) -> Result<()> {
    config.music_kit_id = config.music_kit_id.clamp(0, u16::MAX as i32);
    for (def, preset) in &mut config.presets {
        let defindex: u16 = def.parse().map_err(|_| AppError::invalid("Invalid knife defindex"))?;
        if !(500..=526).contains(&defindex) || preset.paint <= 0 {
            return Err(AppError::invalid("Invalid knife preset"));
        }
        preset.seed = preset.seed.clamp(0, 1000);
        preset.wear = preset.wear.clamp(0.0, 1.0);
        preset.stattrak_count = preset.stattrak_count.max(0);
        preset.name_tag = preset.name_tag.chars().take(20).collect();
        if preset.souvenir_enabled { preset.stattrak_enabled = false; }
    }
    for (def, preset) in &mut config.gun_presets {
        let defindex: u16 = def.parse().map_err(|_| AppError::invalid("Invalid gun defindex"))?;
        if defindex == 0 || defindex >= 500 || preset.paint <= 0 {
            return Err(AppError::invalid("Invalid gun preset"));
        }
        preset.seed = preset.seed.clamp(0, 1000);
        preset.wear = preset.wear.clamp(0.0, 1.0);
        preset.stattrak_count = preset.stattrak_count.max(0);
        preset.name_tag = preset.name_tag.chars().take(20).collect();
        if preset.souvenir_enabled { preset.stattrak_enabled = false; }
    }

    if config.default_knife_defindex != 0
        && !config.presets.contains_key(&config.default_knife_defindex.to_string())
    {
        return Err(AppError::invalid("Default knife has no saved preset"));
    }
    config.glove.seed = config.glove.seed.clamp(0, 1000);
    config.glove.wear = config.glove.wear.clamp(0.0, 1.0);
    if config.glove.enabled && config.glove.defindex == 0 && config.glove.paint == 0 {
        config.glove = GlovePreset { enabled: true, ..GlovePreset::default() };
    }
    if config.glove.enabled
        && (!(4725..=5035).contains(&config.glove.defindex) || config.glove.paint <= 0)
    {
        return Err(AppError::invalid("Invalid glove preset"));
    }
    Ok(())
}

fn save_knife_config(root: &Path, config: &mut KnifeCustomizerConfig) -> Result<()> {
    normalize_knife_config(config)?;
    write_json_atomic(&knife_config_path(root), config)?;
    write_json_atomic(&gun_config_path(root), &config.gun_presets)
}

fn set_knife_customizer_enabled(root: &Path, enabled: bool) -> Result<Option<bool>> {
    let path = knife_config_path(root);
    if path.is_file() {
        let mut config: KnifeCustomizerConfig = serde_json::from_str(&fs::read_to_string(&path)?)?;
        let previous = config.enabled;
        if previous != enabled {
            config.enabled = enabled;
            save_knife_config(root, &mut config)?;
        }
        return Ok(Some(previous));
    }
    Ok(None)
}

fn enter_online_safety(root: &Path, app_config: &mut AppConfig) -> Result<()> {
    let previous = set_knife_customizer_enabled(root, false)?;
    if app_config.cosmetics_enabled_before_online.is_none() {
        app_config.cosmetics_enabled_before_online = previous;
    }
    Ok(())
}

fn leave_online_safety(root: &Path, app_config: &mut AppConfig) -> Result<()> {
    if let Some(previous) = app_config.cosmetics_enabled_before_online.take() {
        set_knife_customizer_enabled(root, previous)?;
    }
    Ok(())
}

#[tauri::command]
fn get_knife_customizer(csgo: String) -> Result<KnifeCustomizerState> {
    let root = csgo_path(&csgo)?;
    let path = knife_config_path(&root);
    let present = path.is_file();
    let mut config = if present { serde_json::from_str(&fs::read_to_string(&path)?)? } else { KnifeCustomizerConfig::default() };
    let gun_path = gun_config_path(&root);
    if gun_path.is_file() {
        config.gun_presets = serde_json::from_str(&fs::read_to_string(gun_path)?)?;
    }
    Ok(KnifeCustomizerState { plugin_present: path.with_file_name("PlayerKnifeCustomizer.dll").is_file(), config_present: present, cs2_running: cs2_running(), config })
}

#[tauri::command]
fn save_knife_customizer(csgo: String, mut config: KnifeCustomizerConfig) -> Result<KnifeCustomizerState> {
    let root = csgo_path(&csgo)?;
    save_knife_config(&root, &mut config)?;
    get_knife_customizer(csgo)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn test_root() -> PathBuf {
        let suffix = SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos();
        std::env::temp_dir().join(format!("cs2bi-knife-config-{suffix}"))
    }

    #[test]
    fn bot_skin_switch_edits_only_its_own_commands_and_preserves_tactics() {
        let original = "bot_randomizer github.com/ed0ard/CS2-Bot-Randomizer music 1\nbind ENTER \"css_callmenu\"\nbh_identity_mode player\n";
        let off = bot_item_commands(original, "skins", false).unwrap();
        assert!(off.starts_with(original));
        assert_eq!(off.matches(" 0\n").count(), 5);
        let on = bot_item_commands(&off, "skins", true).unwrap();
        assert!(on.starts_with(original));
        assert_eq!(on.matches(" 1\n").count(), 6);
        assert!(bot_item_commands(&on, "profiles", false).unwrap().contains("bh_identity_mode bot\n"));
    }

    #[test]
    fn match_cfg_reports_pro_even_with_other_preset_aliases() {
        let cfg = "bot_aim head\r\nbot_aim pro // competitive\r\nalias bot_aim_head \"bot_aim head\"";
        assert_eq!(match_aim_setting(cfg).as_deref(), Some("pro"));
        assert_eq!(match_aim_setting("// bot_aim head"), None);
    }

    #[test]
    fn saved_difficulty_replaces_a_mismatching_active_profile() {
        let root = test_root();
        let presets = root.join("overrides/High");
        fs::create_dir_all(&presets).unwrap();
        fs::write(root.join("overrides/botprofile.vpk"), b"medium").unwrap();
        fs::write(presets.join("botprofile.vpk"), b"high").unwrap();
        apply_difficulty(&root, "High", true).unwrap();
        assert_eq!(fs::read(root.join("overrides/botprofile.vpk")).unwrap(), b"medium");
        apply_difficulty(&root, "High", false).unwrap();
        assert!(same_file(&root.join("overrides/botprofile.vpk"), &presets.join("botprofile.vpk")));
        assert!(apply_difficulty(&root, "../other", false).is_err());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn knife_config_is_clamped_and_written_to_game_plugin_path() {
        let root = test_root();
        let mut presets = BTreeMap::new();
        presets.insert("515".into(), KnifePreset {
            paint: 568,
            seed: 1200,
            wear: -0.25,
            name_tag: "12345678901234567890extra".into(),
            stattrak_enabled: true,
            stattrak_count: -7,
            souvenir_enabled: false,
        });
        let mut config = KnifeCustomizerConfig {
            enabled: true,
            apply_to_human_players: true,
            apply_on_pickup: true,
            default_knife_defindex: 515,
            presets,
            gun_presets: BTreeMap::new(),
            music_kit_id: 0,
            glove: GlovePreset::default(),
        };

        save_knife_config(&root, &mut config).unwrap();

        let path = knife_config_path(&root);
        let saved: KnifeCustomizerConfig = serde_json::from_str(&fs::read_to_string(&path).unwrap()).unwrap();
        let preset = &saved.presets["515"];
        assert_eq!(saved.default_knife_defindex, 515);
        assert_eq!(preset.seed, 1000);
        assert_eq!(preset.wear, 0.0);
        assert_eq!(preset.name_tag, "12345678901234567890");
        assert_eq!(preset.stattrak_count, 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn default_knife_requires_a_matching_preset() {
        let mut config = KnifeCustomizerConfig {
            default_knife_defindex: 515,
            ..KnifeCustomizerConfig::default()
        };
        let error = normalize_knife_config(&mut config).unwrap_err();
        assert_eq!(error.code, "E1002");
        assert!(error.detail.contains("no saved preset"));
    }

    #[test]
    fn legacy_knife_config_without_glove_remains_readable() {
        let json = r#"{
            "enabled": true,
            "apply_to_human_players": true,
            "apply_to_dropped_knives": true,
            "apply_on_pickup": true,
            "default_knife_defindex": 0,
            "presets": {}
        }"#;
        let config: KnifeCustomizerConfig = serde_json::from_str(json).unwrap();
        assert!(!serde_json::to_string(&config).unwrap().contains("apply_to_dropped_knives"));
        assert!(!config.glove.enabled);
        assert_eq!(config.glove.defindex, DEFAULT_GLOVE_DEFINDEX);
        assert_eq!(config.glove.paint, DEFAULT_GLOVE_PAINT);
        assert_eq!(config.music_kit_id, 0);
    }

    #[test]
    fn enabling_an_empty_legacy_glove_uses_the_default_preset() {
        let mut config = KnifeCustomizerConfig::default();
        config.glove = GlovePreset {
            enabled: true,
            defindex: 0,
            paint: 0,
            seed: 0,
            wear: 0.0,
        };

        normalize_knife_config(&mut config).unwrap();

        assert!(config.glove.enabled);
        assert_eq!(config.glove.defindex, DEFAULT_GLOVE_DEFINDEX);
        assert_eq!(config.glove.paint, DEFAULT_GLOVE_PAINT);
        assert_eq!(config.glove.wear, DEFAULT_GLOVE_WEAR);
    }

    #[test]
    fn atomic_json_write_replaces_an_existing_file() {
        let root = test_root();
        let path = root.join("config.json");
        write_json_atomic(&path, &serde_json::json!({ "value": 1 })).unwrap();
        write_json_atomic(&path, &serde_json::json!({ "value": 2 })).unwrap();

        let saved: serde_json::Value = serde_json::from_str(&fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(saved["value"], 2);
        assert!(!path.with_extension("json.tmp").exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn bot_mode_launch_always_includes_insecure_arguments() {
        let (arguments, options) = launch_request(LaunchMode::Bots);
        assert_eq!(arguments, vec!["-applaunch", "730", "-insecure", "-console", "-condebug", "+exec", "local_match_controls.cfg"]);
        assert_eq!(options, "-insecure -console -condebug +exec local_match_controls.cfg");

        let (online_arguments, online_options) = launch_request(LaunchMode::Online);
        assert_eq!(online_arguments, vec!["-applaunch", "730"]);
        assert!(online_options.is_empty());
    }

    #[test]
    fn online_safety_restores_the_previous_cosmetic_state() {
        let root = test_root();
        let mut presets = BTreeMap::new();
        presets.insert("515".into(), KnifePreset {
            paint: 568,
            seed: 42,
            wear: 0.12,
            name_tag: "saved".into(),
            stattrak_enabled: true,
            stattrak_count: 99,
            souvenir_enabled: false,
        });
        let mut config = KnifeCustomizerConfig {
            enabled: true,
            default_knife_defindex: 515,
            presets,
            ..KnifeCustomizerConfig::default()
        };
        save_knife_config(&root, &mut config).unwrap();

        let mut app_config = AppConfig::default();
        enter_online_safety(&root, &mut app_config).unwrap();

        let saved: KnifeCustomizerConfig = serde_json::from_str(
            &fs::read_to_string(knife_config_path(&root)).unwrap(),
        ).unwrap();
        assert!(!saved.enabled);
        assert_eq!(saved.presets.len(), 1);
        assert_eq!(saved.presets["515"].paint, 568);
        assert_eq!(saved.presets["515"].stattrak_count, 99);
        leave_online_safety(&root, &mut app_config).unwrap();
        let restored: KnifeCustomizerConfig = serde_json::from_str(
            &fs::read_to_string(knife_config_path(&root)).unwrap(),
        ).unwrap();
        assert!(restored.enabled);
        assert!(app_config.cosmetics_enabled_before_online.is_none());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn panel_round_trip_preserves_gun_presets() {
        let root = test_root();
        let mut config = KnifeCustomizerConfig::default();
        config.music_kit_id = 36;
        config.gun_presets.insert("7".into(), KnifePreset {
            paint: 661,
            seed: 321,
            wear: 0.08,
            name_tag: String::new(),
            stattrak_enabled: false,
            stattrak_count: 12,
            souvenir_enabled: true,
        });

        save_knife_config(&root, &mut config).unwrap();
        let saved: KnifeCustomizerConfig =
            serde_json::from_str(&fs::read_to_string(knife_config_path(&root)).unwrap()).unwrap();
        assert_eq!(saved.music_kit_id, 36);
        let ak = &saved.gun_presets["7"];
        assert_eq!(ak.paint, 661);
        assert_eq!(ak.seed, 321);
        assert!(ak.souvenir_enabled);
        assert!(!ak.stattrak_enabled);
        fs::remove_dir_all(root).unwrap();
    }
}

pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _, _| { if let Some(w) = app.get_webview_window("main") { let _ = w.set_focus(); } }))
        .plugin(tauri_plugin_clipboard_manager::init())
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_opener::init())
        .invoke_handler(tauri::generate_handler![get_config, save_config, detect_directories, select_directory,
            cleanup_backups, validate_files, get_difficulty, set_difficulty, get_mode, set_mode,
            reconcile_launch_options, launch_cs2, launch_full_match, get_pro_match, save_pro_match, get_match_report,
            get_local_igl_status, set_local_igl_enabled, set_local_igl_preset, toggle_strata_engine, toggle_ollama_7b, open_prompt_forge, start_local_igl,
            reconcile_core_json, get_bot_items, set_bot_item,
            get_presets, set_aim, set_nades, get_drop_knives, set_drop_knives,
            get_knife_customizer, save_knife_customizer])
        .run(tauri::generate_context!())
        .expect("error while running CS2BotImproverPlus");
}
