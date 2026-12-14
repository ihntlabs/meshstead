mod sidecar;

use serde_json::Value;
use sidecar::{show_main_window, BridgeSnapshot, SidecarManager};
use tauri::{
    menu::{Menu, MenuItem, PredefinedMenuItem},
    tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent},
    AppHandle, Emitter, Manager, RunEvent, WindowEvent,
};
use tauri_plugin_deep_link::DeepLinkExt;

#[tauri::command]
fn get_bridge_snapshot(state: tauri::State<SidecarManager>) -> BridgeSnapshot {
    state.snapshot()
}

#[tauri::command]
fn send_bridge_command(
    state: tauri::State<SidecarManager>,
    command: Value,
) -> Result<(), String> {
    state.send_command(&command)
}

#[tauri::command]
fn take_pending_deep_link(state: tauri::State<SidecarManager>) -> Option<String> {
    state.take_pending_deep_link()
}

#[tauri::command]
fn restart_sidecar(app: AppHandle, state: tauri::State<SidecarManager>) {
    state.shutdown();
    state.spawn(app);
}

fn handle_deep_link(app: &AppHandle, raw_url: &str) {
    if !raw_url.starts_with("meshstead://") {
        return;
    }
    app.state::<SidecarManager>()
        .set_pending_deep_link(raw_url.to_string());
    let _ = app.emit("deep-link-url", raw_url);
    show_main_window(app);
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    let app = tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, argv, _cwd| {
            if let Some(url) = argv.iter().find(|a| a.starts_with("meshstead://")) {
                handle_deep_link(app, url);
            } else {
                show_main_window(app);
            }
        }))
        .plugin(tauri_plugin_deep_link::init())
        .plugin(tauri_plugin_autostart::init(
            tauri_plugin_autostart::MacosLauncher::LaunchAgent,
            Some(vec!["--minimized"]),
        ))
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_notification::init())
        .plugin(tauri_plugin_opener::init())
        .manage(SidecarManager::new())
        .setup(|app| {
            let open_item =
                MenuItem::with_id(app, "open", "Open Meshstead Node", true, None::<&str>)?;
            let sep1 = PredefinedMenuItem::separator(app)?;
            let revoke_item = MenuItem::with_id(
                app,
                "revoke_cua",
                "Revoke Desktop Control (CUA)",
                true,
                None::<&str>,
            )?;
            let reconnect_item =
                MenuItem::with_id(app, "reconnect", "Reconnect", true, None::<&str>)?;
            let sep2 = PredefinedMenuItem::separator(app)?;
            let quit_item =
                MenuItem::with_id(app, "quit", "Quit Meshstead Node", true, None::<&str>)?;

            let tray_menu = Menu::with_items(
                app,
                &[
                    &open_item,
                    &sep1,
                    &revoke_item,
                    &reconnect_item,
                    &sep2,
                    &quit_item,
                ],
            )?;

            let mut tray_builder = TrayIconBuilder::with_id("main-tray")
                .menu(&tray_menu)
                .tooltip("Meshstead Node")
                .show_menu_on_left_click(false)
                .on_menu_event(|app, event| match event.id.as_ref() {
                    "open" => show_main_window(app),
                    "revoke_cua" => {
                        let _ = app
                            .state::<SidecarManager>()
                            .send_command(&serde_json::json!({ "type": "revoke_cua" }));
                    }
                    "reconnect" => {
                        let _ = app
                            .state::<SidecarManager>()
                            .send_command(&serde_json::json!({ "type": "reconnect" }));
                    }
                    "quit" => {
                        app.state::<SidecarManager>().shutdown();
                        app.exit(0);
                    }
                    _ => {}
                })
                .on_tray_icon_event(|tray, event| {
                    if let TrayIconEvent::Click {
                        button: MouseButton::Left,
                        button_state: MouseButtonState::Up,
                        ..
                    } = event
                    {
                        show_main_window(tray.app_handle());
                    }
                });

            if let Some(icon) = app.default_window_icon().cloned() {
                tray_builder = tray_builder.icon(icon);
            }
            tray_builder.build(app)?;

            if let Ok(Some(urls)) = app.deep_link().get_current() {
                if let Some(first) = urls.first() {
                    handle_deep_link(app.handle(), first.as_str());
                }
            }

            let app_handle_for_dl = app.handle().clone();
            app.deep_link().on_open_url(move |event| {
                if let Some(first) = event.urls().first() {
                    handle_deep_link(&app_handle_for_dl, first.as_str());
                }
            });

            let sidecar = app.state::<SidecarManager>();
            sidecar.spawn(app.handle().clone());

            let minimized = std::env::args().any(|a| a == "--minimized");
            if !minimized {
                show_main_window(app.handle());
            }

            Ok(())
        })
        .on_window_event(|window, event| {
            if window.label() == "main" {
                if let WindowEvent::CloseRequested { api, .. } = event {
                    api.prevent_close();
                    let _ = window.hide();
                }
            }
        })
        .invoke_handler(tauri::generate_handler![
            get_bridge_snapshot,
            send_bridge_command,
            take_pending_deep_link,
            restart_sidecar
        ])
        .build(tauri::generate_context!())
        .expect("error while building Meshstead Node");

    app.run(|app_handle, event| {
        if let RunEvent::Exit = event {
            app_handle.state::<SidecarManager>().shutdown();
        }
    });
}
