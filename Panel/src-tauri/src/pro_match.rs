use super::{write_json_atomic, AppError, Result};
use serde::{Deserialize, Serialize};
use std::{fs, path::{Path, PathBuf}};

pub(super) const MAPS: [&str; 7] = ["de_dust2", "de_mirage", "de_inferno", "de_nuke", "de_ancient", "de_anubis", "de_cache"];
pub(super) fn map_id(value: &str) -> Result<&'static str> {
    MAPS.iter().copied().find(|m| *m == value).ok_or_else(|| AppError::invalid("请选择列表中的比赛地图。"))
}
fn default_map() -> String { "de_dust2".into() }

#[derive(Serialize, Deserialize, Clone)]
pub(super) struct Selection {
    pub enabled: bool,
    pub home: String,
    pub away: String,
    #[serde(default = "default_map")]
    pub map: String,
    #[serde(rename = "replacePlayer", default, skip_serializing_if = "Option::is_none")]
    pub replace_player: Option<String>,
}
impl Default for Selection {
    fn default() -> Self { Self { enabled: true, home: "tyloo".into(), away: "vitality".into(), map: default_map(), replace_player: None } }
}
#[derive(Serialize, Deserialize)]
pub(super) struct Player { name: String, role: String, #[serde(default)] detail: String, #[serde(default)] strength: Option<u8> }
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct MapRecord { wins: u32, losses: u32 }
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Team { id: String, name: String, #[serde(default)] short_name: String, #[serde(default)] competition: String, strength: f64, #[serde(default)] as_of: String, #[serde(default)] map_records: std::collections::BTreeMap<String, MapRecord>, players: Vec<Player> }
#[derive(Deserialize)]
struct Catalog { teams: Vec<Team> }
#[derive(Serialize)]
pub(super) struct MatchSetup { teams: Vec<Team>, selection: Selection, maps: &'static [&'static str] }

fn directory(root: &Path) -> PathBuf { root.join("addons/counterstrikesharp/plugins/ProTeams") }
fn read_json<T: serde::de::DeserializeOwned>(path: &Path) -> Result<T> {
    let text = fs::read_to_string(path)?;
    Ok(serde_json::from_str(text.trim_start_matches('\u{feff}'))?)
}
fn catalog(root: &Path) -> Result<Catalog> {
    let path = directory(root).join("teams.json");
    let db: Catalog = read_json(&path)?;
    if db.teams.len() < 2 || db.teams.iter().any(|t| t.id.is_empty() || t.name.is_empty() || t.players.len() != 5 ||
        t.players.iter().any(|p| p.name.trim().is_empty() || p.strength.is_some_and(|rating| rating > 100))) {
        return Err(AppError::invalid("职业战队名单缺失或首发人数有误。"));
    }
    Ok(db)
}
fn validate(selection: &mut Selection, teams: &[Team], require_current_seat: bool) -> Result<()> {
    map_id(&selection.map)?;
    if selection.home == selection.away || [&selection.home, &selection.away].iter().any(|id| !teams.iter().any(|t| &t.id == *id)) {
        return Err(AppError::invalid("请选择两支不同的参赛战队。"));
    }
    if let Some(name) = selection.replace_player.as_deref() {
        let name = name.trim();
        let current = teams.iter().find(|team| team.id == selection.home)
            .and_then(|team| team.players.iter().find(|player| player.name.eq_ignore_ascii_case(name)));
        if !name.is_empty() && current.is_none() && require_current_seat {
            return Err(AppError::invalid("请选择当前己方阵容中的选手。"));
        }
        selection.replace_player = current.map(|player| player.name.clone());
    }
    Ok(())
}
pub(super) fn load(root: &Path) -> Result<MatchSetup> {
    let db = catalog(root)?;
    let file = directory(root).join("selection.json");
    let mut selection = if file.is_file() { read_json(&file)? } else { Selection::default() };
    validate(&mut selection, &db.teams, false)?;
    Ok(MatchSetup { teams: db.teams, selection, maps: &MAPS })
}
pub(super) fn save(root: &Path, mut selection: Selection) -> Result<Selection> {
    validate(&mut selection, &catalog(root)?.teams, true)?;
    write_json_atomic(&directory(root).join("selection.json"), &selection)?;
    Ok(selection)
}
pub(super) fn selected_map(root: &Path) -> Result<&'static str> {
    map_id(&load(root)?.selection.map)
}

#[cfg(test)]
mod tests {
    use super::*;
    use super::super::{local_match_request, launch_request, LaunchMode};
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn full_match_uses_the_selected_map_only_in_the_local_worker() {
        let original = launch_request(LaunchMode::Online).0;
        for id in MAPS {
            let (args, _) = local_match_request(Some(id)).unwrap();
            assert!(args.contains(&"-insecure"));
            assert!(args.ends_with(&["+game_type","0","+game_mode","1","+sv_skirmish_id","0","+map",id]));
        }
        assert!(local_match_request(Some("de_cache +quit")).is_err());
        assert!(!local_match_request(None).unwrap().0.contains(&"+map"));
        assert_eq!(original, vec!["-applaunch","730"]);
    }

    #[test]
    fn existing_selection_defaults_to_dust_and_writes_only_valid_pairs() {
        let root = std::env::temp_dir().join(format!("pro-match-{}",SystemTime::now().duration_since(UNIX_EPOCH).unwrap().as_nanos()));
        let dir = directory(&root);
        fs::create_dir_all(&dir).unwrap();
        let teams: Vec<_> = ["tyloo","vitality","third"].into_iter().map(|id| serde_json::json!({
            "id": id, "name": id, "strength": 86, "players": (0..5).map(|n| serde_json::json!({"name":format!("{id}{n}"),"role":"rifle","strength":70+n})).collect::<Vec<_>>()
        })).collect();
        fs::write(dir.join("teams.json"),serde_json::json!({"teams":teams}).to_string()).unwrap();
        fs::write(dir.join("selection.json"),r#"{"enabled":true,"home":"tyloo","away":"vitality"}"#).unwrap();
        assert_eq!(selected_map(&root).unwrap(),"de_dust2");
        let setup = load(&root).unwrap();
        assert_eq!(setup.teams[0].players[4].strength, Some(74));
        let orig = setup.selection;
        assert!(orig.replace_player.is_none());
        let selection = Selection {map:"de_cache".into(),home:"third".into(), ..orig};
        save(&root,selection.clone()).unwrap();
        assert!(save(&root,Selection {away:"third".into(), ..selection.clone()}).is_err());
        assert!(save(&root,Selection {home:"missing".into(), ..selection.clone()}).is_err());
        assert_eq!(selected_map(&root).unwrap(),"de_cache");
        assert_eq!(load(&root).unwrap().selection.home,"third");
        for n in 0..5 {
            let named = Selection { replace_player: Some(format!("  THIRD{n} ")), ..selection.clone() };
            save(&root,named).unwrap();
            assert_eq!(load(&root).unwrap().selection.replace_player,Some(format!("third{n}")));
        }
        let json: serde_json::Value = read_json(&dir.join("selection.json")).unwrap();
        assert_eq!(json["replacePlayer"],"third4");
        assert!(save(&root,Selection { replace_player: Some("tyloo0".into()), ..selection.clone() }).is_err());
        assert_eq!(load(&root).unwrap().selection.replace_player.as_deref(),Some("third4"));
        fs::write(dir.join("selection.json"),r#"{"enabled":true,"home":"third","away":"vitality","replacePlayer":"retired"}"#).unwrap();
        assert!(load(&root).unwrap().selection.replace_player.is_none());
        let auto = Selection {replace_player: Some("  ".into()), ..selection};
        save(&root, auto).unwrap();
        let json: serde_json::Value = read_json(&dir.join("selection.json")).unwrap();
        assert!(json.get("replacePlayer").is_none());
        fs::remove_dir_all(root).unwrap();
    }
}
