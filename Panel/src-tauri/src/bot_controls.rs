use super::{cfg_paths, mode_files::replace_file, AppError, Result};
use std::{fs, path::Path};

const KNIFE_MODELS: &[u16] = &[500,503,505,506,507,508,509,512,514,515,516,517,518,519,520,521,522,523,525,526];

fn binding(line: &str) -> Option<(&str, &str)> {
    let (command, rest) = line.trim().split_once(char::is_whitespace)?;
    if !command.eq_ignore_ascii_case("bind") { return None; }
    let (key, action) = rest.trim_start().split_once(char::is_whitespace)?;
    Some((key.trim_matches('"'), action.trim()))
}

fn managed_action(action: &str) -> bool {
    let action = action.split("//").next().unwrap_or("").trim().trim_matches('"');
    action.is_empty() || action.split(';').all(|part| {
        let mut words = part.split_whitespace();
        words.next().is_some_and(|w| w.eq_ignore_ascii_case("subclass_create"))
            && words.next().is_some_and(|w| w.parse::<u16>().is_ok())
            && words.next().is_none()
    })
}

fn drop_binding(key: &str, selected: &[u16]) -> Result<String> {
    if key.is_empty() || !key.bytes().all(|b| b.is_ascii_alphanumeric() || b"_\\',./-=[]".contains(&b) || b == 96) {
        return Err(AppError::invalid("不支持这个按键。"));
    }
    if ["enter","return","kp_enter","scancode40","scancode88"].iter().any(|k| key.eq_ignore_ascii_case(k)) {
        return Err(AppError::invalid("两个回车键已用于战术菜单，请选其他出刀键。"));
    }
    if selected.iter().any(|id| !KNIFE_MODELS.contains(id)) {
        return Err(AppError::invalid("无效的刀型。"));
    }
    let commands = selected.iter().map(|id| format!("subclass_create {id}")).collect::<Vec<_>>().join(";");
    Ok(format!("bind {key} \"{commands}\""))
}

fn rewrite(text: &str, old_key: &str, key: &str, replacement: &str) -> Result<String> {
    let newline = if text.contains("\r\n") { "\r\n" } else { "\n" };
    let mut lines = Vec::new();
    let mut replaced = false;
    for line in text.lines() {
        if let Some((bound, action)) = binding(line) {
            let target = bound.eq_ignore_ascii_case(key);
            if target && !managed_action(action) {
                return Err(AppError::invalid(format!("人机配置中 {key} 已绑定其他操作。")));
            }
            if (target || bound.eq_ignore_ascii_case(old_key)) && managed_action(action) {
                if !replaced { lines.push(replacement); replaced = true; }
                continue;
            }
        }
        lines.push(line);
    }
    if !replaced { lines.push(replacement); }
    Ok(lines.join(newline) + newline)
}

pub(super) fn save(root: &Path, old_key: &str, key: &str, selected: &[u16]) -> Result<()> {
    let replacement = drop_binding(key, selected)?;
    edit_cfgs(root, |text| rewrite(text, old_key, key, &replacement))?;
    write_client(root, key, selected)
}

pub(super) fn write_client(root: &Path, key: &str, selected: &[u16]) -> Result<()> {
    let bind = drop_binding(key, selected)?;
    let contents = format!("bind ENTER \"css_callmenu\"\r\nbind KP_ENTER \"css_callmenu keypad\"\r\n{bind}\r\n");
    replace_file(&root.join("cfg/local_match_controls.cfg"), None, contents.as_bytes())?;
    Ok(())
}

pub(super) fn edit_cfgs(root: &Path, change: impl Fn(&str) -> Result<String>) -> Result<()> {
    let mut edits = Vec::new();
    for path in cfg_paths(root) {
        let old = fs::read_to_string(&path)?;
        let new = change(&old)?;
        edits.push((path, old, new));
    }
    for (index, (path, old, new)) in edits.iter().enumerate() {
        if let Err(error) = replace_file(path, Some(old.as_bytes()), new.as_bytes()) {
            for (done, before, after) in edits[..index].iter().rev() {
                replace_file(done, Some(after.as_bytes()), before.as_bytes())?;
            }
            return Err(error.into());
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn changing_or_clearing_models_preserves_both_enter_keys_and_custom_binds() {
        let text = "bind ENTER \"css_callmenu\"\r\nbind \"6\" \"subclass_create 515\"\r\nbind KP_ENTER \"css_callmenu keypad\"\r\nbind j \"+jump\"\r\n";
        for models in [vec![507,514,526], vec![]] {
            let replacement = drop_binding("7", &models).unwrap();
            let result = rewrite(text, "6", "7", &replacement).unwrap();
            assert_eq!(result, text.replace("bind \"6\" \"subclass_create 515\"", &replacement));
            assert_eq!(rewrite(&result, "7", "7", &replacement).unwrap(), result);
        }
    }

    #[test]
    fn reserved_keys_and_unrelated_bindings_are_protected() {
        for key in ["enter","KP_ENTER","scancode88",";","a\nb"] { assert!(drop_binding(key, &[507]).is_err()); }
        assert!(drop_binding("6", &[501]).is_err());
        let text = "bind \"6\" \"slot6\"\nbind 0 \"subclass_create 500\"\n";
        assert!(rewrite(text, "7", "6", "bind 6 \"\"").is_err());
        assert_eq!(rewrite(text, "6", "7", "bind 7 \"\"").unwrap(), text.to_owned() + "bind 7 \"\"\n");
    }
}
