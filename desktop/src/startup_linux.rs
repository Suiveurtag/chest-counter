use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

use crate::linux;

fn entry(data_dir: &Path, key: &str, suffix: &str) -> PathBuf {
    let directory = linux::xdg_directory("XDG_CONFIG_HOME", ".config").join("autostart");
    let profile = if crate::same_path(data_dir, &crate::default_data_dir()) {
        String::new()
    } else {
        format!("-{key}")
    };
    directory.join(format!("app.chestcounter.squad{profile}{suffix}.desktop"))
}

fn quote_exec(arg: &Path) -> String {
    let escaped = arg
        .to_string_lossy()
        .replace('\\', "\\\\")
        .replace('"', "\\\"")
        .replace('$', "\\$")
        .replace('`', "\\`")
        .replace('%', "%%");
    format!("\"{}\"", escaped.replace('\\', "\\\\"))
}

pub fn apply(at_login: bool, with_fortnite: bool, data_dir: &Path, key: &str) -> Option<String> {
    if cfg!(debug_assertions) {
        return (at_login || with_fortnite)
            .then(|| "startup options need the release build".into());
    }
    configure(at_login, with_fortnite, data_dir, key)
        .err()
        .map(|error| error.to_string())
}

fn configure(at_login: bool, with_fortnite: bool, data_dir: &Path, key: &str) -> io::Result<()> {
    let standby = data_dir.join("fortnite-standby");
    let exe = std::env::current_exe()?;
    set_entry(
        &entry(data_dir, key, ""),
        at_login,
        &exe,
        "--minimized",
        data_dir,
    )?;
    set_entry(
        &entry(data_dir, key, "-standby"),
        with_fortnite,
        &exe,
        "--standby",
        data_dir,
    )?;
    if with_fortnite {
        fs::write(&standby, "")?;
        spawn(&exe, "--standby", data_dir)?;
    } else {
        remove_if_present(&standby)?;
    }
    Ok(())
}

fn set_entry(
    file: &Path,
    enabled: bool,
    exe: &Path,
    mode: &str,
    data_dir: &Path,
) -> io::Result<()> {
    if !enabled {
        return remove_if_present(file);
    }
    let exec = format!("{} {mode} --data {}", quote_exec(exe), quote_exec(data_dir));
    fs::create_dir_all(file.parent().unwrap())?;
    fs::write(
        file,
        format!(
        "[Desktop Entry]\nType=Application\nName=Chest Counter Squad\nExec={exec}\nTerminal=false\n"
    ),
    )
}

fn remove_if_present(path: &Path) -> io::Result<()> {
    match fs::remove_file(path) {
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
        result => result,
    }
}

fn game_running(name: &str) -> bool {
    let Ok(processes) = fs::read_dir("/proc") else {
        return false;
    };
    processes
        .flatten()
        .filter(|entry| {
            entry
                .file_name()
                .to_string_lossy()
                .bytes()
                .all(|byte| byte.is_ascii_digit())
        })
        .any(|entry| {
            let Ok(cmdline) = fs::read(entry.path().join("cmdline")) else {
                return false;
            };
            cmdline.split(|byte| *byte == 0).take(2).any(|arg| {
                arg.rsplit(|byte| matches!(*byte, b'/' | b'\\'))
                    .next()
                    .is_some_and(|basename| basename.eq_ignore_ascii_case(name.as_bytes()))
            })
        })
}

pub fn run_standby(data_dir: &Path) -> io::Result<i32> {
    let Some(_watcher) = linux::lock(&data_dir.join("standby.lock"))? else {
        return Ok(0);
    };
    let standby = data_dir.join("fortnite-standby");
    let exe = std::env::current_exe()?;
    let game = std::env::var("CC_GAME_PROCESS")
        .ok()
        .filter(|name| !name.is_empty())
        .unwrap_or_else(|| "FortniteClient-Win64-Shipping.exe".into());
    let mut was_running = false;
    while standby.is_file() {
        let running = game_running(&game);
        if running && !was_running && linux::lock(&data_dir.join("app.lock"))?.is_some() {
            spawn(&exe, "--minimized", data_dir)?;
        }
        was_running = running;
        std::thread::sleep(Duration::from_secs(5));
    }
    Ok(0)
}

fn spawn(exe: &Path, mode: &str, data_dir: &Path) -> io::Result<()> {
    let mut child = Command::new(exe)
        .arg(mode)
        .arg("--data")
        .arg(data_dir)
        .spawn()?;
    std::thread::spawn(move || {
        let _ = child.wait();
    });
    Ok(())
}
