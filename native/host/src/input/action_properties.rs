//! Input-only checks. Never attach a real pointer or send OS events.
use super::model::{
    Key, MonitorRect, MouseButton, Point, PortError, VirtualScreen, WindowIdentity,
};
use super::{action, wiring, InputManager, InputPort, PointerPort};
use crate::ipc::IpcError;
use serde_json::{json, Value};
use std::sync::{Arc, Mutex};

#[derive(Default, Clone)]
struct Sink {
    events: Arc<Mutex<Vec<String>>>,
    physical_left: bool,
}

impl Sink {
    fn record(&self, event: String) {
        self.events.lock().unwrap().push(event);
    }
}

impl InputPort for Sink {
    fn move_to(&self, x: i64, y: i64) -> Result<(), PortError> {
        self.record(format!("move {x} {y}"));
        Ok(())
    }
    fn set_button(&self, button: MouseButton, down: bool) -> Result<(), PortError> {
        self.record(format!("{} {down}", button.as_str()));
        Ok(())
    }
    fn key_event(&self, key: &Key, down: bool) -> Result<(), PortError> {
        self.record(format!("{} {down}", key.name));
        Ok(())
    }
    fn externally_held(&self, vk: u16) -> bool {
        vk == 1 && self.physical_left
    }
    fn release_keys(&self, _: &str, keys: &[Key], buttons: &[MouseButton]) {
        for button in buttons.iter().rev() {
            self.set_button(*button, false).unwrap();
        }
        for key in keys.iter().rev() {
            self.key_event(key, false).unwrap();
        }
    }
    fn unicode_text(&self, _: &str) -> Result<(), PortError> {
        unreachable!()
    }
    fn wheel(&self, _: i32) -> Result<(), PortError> {
        unreachable!()
    }
}

struct Pointer;
impl PointerPort for Pointer {
    fn virtual_screen(&self) -> VirtualScreen {
        VirtualScreen {
            x: -100,
            y: 0,
            cx: 200,
            cy: 100,
        }
    }
    fn cursor_pos(&self) -> Result<Point, IpcError> {
        Ok(Point { x: -30, y: 25 })
    }
    fn foreground_window(&self) -> WindowIdentity {
        unreachable!()
    }
}

fn manager(sink: &Sink) -> InputManager {
    let region = wiring::SystemRegionResolution::with_monitors(Box::new(|| {
        vec![MonitorRect {
            x: -100,
            y: 0,
            width: 200,
            height: 100,
        }]
    }));
    InputManager::new(
        Box::new(sink.clone()),
        Box::new(Pointer),
        Box::new(region),
        Box::new(wiring::SystemClock::new()),
    )
}

fn send(m: &mut InputManager, owner: &str, id: &str, raw: Value) -> Result<(), IpcError> {
    let lease = m.leases.get_by_execution(owner).unwrap().lease_id.clone();
    m.dispatch_action(owner, lease.as_str(), id, 0, &action::parse_action(&raw)?)?;
    Ok(())
}

#[test]
fn unrelated_root_cannot_release_and_shutdown_drains_once() {
    let sink = Sink::default();
    let mut m = manager(&sink);
    for owner in ["owner", "other"] {
        m.acquire_lease(owner, Default::default()).unwrap();
    }
    for id in ["k1", "k2"] {
        send(
            &mut m,
            "owner",
            id,
            json!({"kind":"key","state":"down","key":"a"}),
        )
        .unwrap();
    }
    let down = json!({"kind":"mouse_down","button":"left"});
    send(&mut m, "owner", "down", down.clone()).unwrap();
    assert!(send(&mut m, "other", "conflict", down).is_err());
    assert!(send(
        &mut m,
        "other",
        "unowned",
        json!({"kind":"mouse_up","button":"left"})
    )
    .is_err());
    assert_eq!(*sink.events.lock().unwrap(), ["a true", "left true"]);
    m.close_all("engine_exit");
    m.close_all("already_closed");
    assert_eq!(
        *sink.events.lock().unwrap(),
        ["a true", "left true", "left false", "a false"]
    );
}

#[test]
fn held_physical_button_and_outside_curve_never_start_input() {
    let sink = Sink {
        physical_left: true,
        ..Default::default()
    };
    let mut m = manager(&sink);
    m.acquire_lease("root", Default::default()).unwrap();
    assert_eq!(
        send(
            &mut m,
            "root",
            "held",
            json!({"kind":"mouse_down","button":"left"})
        )
        .unwrap_err()
        .code,
        "INPUT_FAILED"
    );
    let curve = json!({"version":1,"curve":{"c1":[0,300],"c2":[0,300]}});
    assert_eq!(
        send(
            &mut m,
            "root",
            "curve",
            json!({"kind":"move","x":25,"y":25,
        "duration_ms":150,"policy":curve})
        )
        .unwrap_err()
        .code,
        "REGION_LIMIT_VIOLATION"
    );
    m.close_all("engine_exit");
    assert!(sink.events.lock().unwrap().is_empty());
}

#[test]
fn entire_drag_is_checked_before_press() {
    let sink = Sink::default();
    let mut m = manager(&sink);
    m.acquire_lease("root", Default::default()).unwrap();
    let drag = json!({"kind":"drag","from":{"x":-20,"y":30},"to":{"x":60,"y":30},"duration_ms":120,
        "policy":{"version":1,"curve":{"c1":[0,-200],"c2":[0,-200]}}});
    assert_eq!(
        send(&mut m, "root", "drag", drag).unwrap_err().code,
        "REGION_LIMIT_VIOLATION"
    );
    assert!(sink.events.lock().unwrap().is_empty());
}
