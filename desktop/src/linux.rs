use std::fs::{self, File, TryLockError};
use std::io;
use std::os::unix::net::UnixDatagram;
use std::path::{Path, PathBuf};
use std::time::Duration;

use tauri::AppHandle;

use crate::{shell, startup, Args};

pub fn xdg_directory(name: &str, fallback: &str) -> PathBuf {
    std::env::var_os(name)
        .map(PathBuf::from)
        .filter(|path| path.is_absolute())
        .unwrap_or_else(|| {
            PathBuf::from(std::env::var_os("HOME").unwrap_or_default()).join(fallback)
        })
}

pub fn lock(path: &Path) -> io::Result<Option<File>> {
    let file = File::options()
        .write(true)
        .create(true)
        .truncate(false)
        .open(path)?;
    match file.try_lock() {
        Ok(()) => Ok(Some(file)),
        Err(TryLockError::WouldBlock) => Ok(None),
        Err(TryLockError::Error(error)) => Err(error),
    }
}

fn socket_path(data_dir: &Path, key: &str) -> PathBuf {
    let directory = std::env::var_os("XDG_RUNTIME_DIR")
        .map(PathBuf::from)
        .filter(|path| path.is_absolute() && path.is_dir())
        .unwrap_or_else(|| data_dir.into());
    directory.join(format!("{key}.sock"))
}

pub fn run(args: Args) -> i32 {
    match run_inner(args) {
        Ok(code) => code,
        Err(error) => {
            eprintln!("Chest Counter Squad: {error}");
            1
        }
    }
}

fn run_inner(args: Args) -> io::Result<i32> {
    if args.standby {
        return startup::run_standby(&args.data_dir);
    }

    let command = std::env::args().skip(1).find_map(|arg| match arg.as_str() {
        "--toggle-overlay" => Some("overlay"),
        "--lock-overlay" => Some("lock"),
        _ => None,
    });

    if command.is_none() {
        fs::create_dir_all(&args.data_dir)?;
    }
    let key = crate::instance_key(&args.data_dir);
    let path = socket_path(&args.data_dir, &key);
    if let Some(command) = command {
        UnixDatagram::unbound()?.send_to(command.as_bytes(), path)?;
        return Ok(0);
    }

    let Some(_instance) = lock(&args.data_dir.join("app.lock"))? else {
        if args.show || !args.minimized {
            let sender = UnixDatagram::unbound()?;
            for _ in 0..20 {
                if sender.send_to(b"open", &path).is_ok() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(50));
            }
        }
        return Ok(0);
    };

    match fs::remove_file(&path) {
        Ok(()) => {}
        Err(error) if error.kind() == io::ErrorKind::NotFound => {}
        Err(error) => return Err(error),
    }
    let commands = UnixDatagram::bind(&path)?;
    // The overlay needs absolute positioning and global shortcuts, which GTK's Wayland backend does not provide.
    if std::env::var_os("DISPLAY").is_some() && std::env::var_os("GDK_BACKEND").is_none() {
        std::env::set_var("GDK_BACKEND", "x11");
    }
    let code = shell::run(args, key, commands);
    let _ = fs::remove_file(path);
    Ok(code)
}

pub fn listen(commands: UnixDatagram, app: AppHandle) {
    std::thread::spawn(move || {
        let mut buffer = [0; 8];
        while let Ok(count) = commands.recv(&mut buffer) {
            match &buffer[..count] {
                b"open" => {
                    let handle = app.clone();
                    let _ = app.run_on_main_thread(move || shell::show_main(&handle));
                }
                b"overlay" => shell::flip_overlay(&app, "enabled"),
                b"lock" => shell::flip_overlay(&app, "locked"),
                _ => {}
            }
        }
    });
}
