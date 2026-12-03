//! Headless tests: Rune's real layout and hit testing on a virtual clock, no window. The map and the source
//! view are driven by clicks the way a person would.

use std::time::Instant;

use gui_model::RunModel;
use rune::{Env, Runtime};

use crate::{Gui, Screen, view};

fn demo_until(n: usize, until_ms: f64) -> RunModel {
    let mut m = RunModel::new();
    for line in gui_model::demo::run(n).into_iter().take_while(|l| l.ms <= until_ms) {
        m.apply(line);
    }
    m
}

fn runtime(model: RunModel) -> Runtime<Gui> {
    let mut rt = Runtime::new(Gui::over(model), view, (1280.0, 820.0), Env { system_dark: true, scale: 2.0 });
    rt.frame(0.0);
    rt
}

fn click(rt: &mut Runtime<Gui>, x: f32, y: f32) {
    rt.pointer_down(x, y);
    rt.pointer_up(x, y);
    rt.frame(1.0 / 60.0);
}

#[test]
fn clicking_a_tile_opens_its_file_and_back_returns_to_the_map() {
    let mut rt = runtime(demo_until(300, 15_000.0));
    let (x, y) = rt.find("tile:0").expect("the first file's tile");
    click(&mut rt, x, y - 8.0);
    assert_eq!(rt.state.screen, Screen::File(0));
    rt.frame(1.0 / 60.0);
    let (x, y) = rt.find("back").expect("the back button");
    click(&mut rt, x, y);
    assert_eq!(rt.state.screen, Screen::Map);
}

#[test]
fn clicking_a_square_selects_that_mutant_in_its_file() {
    let mut rt = runtime(demo_until(300, 15_000.0));
    let rect = rt.presented("cells2").expect("the third file's squares").0;
    // The second square on the first row.
    click(&mut rt, rect[0] + crate::map::PITCH + 4.0, rect[1] + 4.0);
    let want = rt.state.model.files[2].mutants[1];
    assert_eq!(rt.state.selected, Some(want));
    assert_eq!(rt.state.screen, Screen::File(2));
    rt.frame(1.0 / 60.0);
    assert!(rt.find("diff").is_some(), "the selected mutant's diff opens under its line");
}

#[test]
fn the_window_draws_every_stage_of_a_run_without_panicking() {
    let lines = gui_model::demo::run(400);
    let mut rt = runtime(RunModel::new());
    let mut it = lines.into_iter().peekable();
    let mut t = 0.0;
    while it.peek().is_some() {
        t += 250.0;
        while let Some(l) = it.next_if(|l| l.ms <= t) {
            rt.update(|s, _| s.model.apply(l));
        }
        rt.frame(1.0 / 60.0);
    }
    assert_eq!(rt.state.model.exit_code, Some(0));
    let (x, y) = rt.find("tile:1").unwrap();
    click(&mut rt, x, y - 8.0);
    rt.frame(1.0 / 60.0);
    assert_eq!(rt.state.screen, Screen::File(1));
    let line = rt.state.selected.map_or(1, |m| rt.state.model.mutants[m].first_line());
    assert!(rt.find(&format!("l{line}")).is_some(), "the opened file's lines are mounted around the selection");
}

#[test]
fn clicking_a_snippet_opens_its_mutations_then_steps_out_then_closes() {
    let mut model = RunModel::new();
    for raw in [
        r#"{"ev":"hello","ms":0,"schema":1,"version":"0","title":"t","lanes":1,"cold_slots":0}"#,
        // `a + b` has two mutants on the same span; `a + b > 0` around it has one.
        r#"{"ev":"catalog","ms":1,"root":"/r","files":[{"path":"A.cs","lang":"csharp","text":"class A\n  x = a + b > 0;\n"}],
            "mutants":[
             {"id":1,"file":0,"span":[2,7,2,12],"op":"Arithmetic","symbol":"+ -> -","replacement":"a - b","route":"warm","data":false},
             {"id":2,"file":0,"span":[2,7,2,12],"op":"Arithmetic","symbol":"+ -> *","replacement":"a * b","route":"warm","data":false},
             {"id":3,"file":0,"span":[2,7,2,16],"op":"Relational","symbol":"> -> >=","replacement":"a + b >= 0","route":"warm","data":false}]}"#,
    ] {
        model.apply(gui_model::parse_line(raw).unwrap().unwrap());
    }
    let id = |m: &RunModel, id| m.mutant_by_id(id).unwrap();
    let (one, two, three) = (id(&model, 1), id(&model, 2), id(&model, 3));
    let mut gui = Gui::over(model);
    gui.screen = Screen::File(0);
    let mut rt = Runtime::new(gui, view, (1280.0, 820.0), Env { system_dark: true, scale: 2.0 });
    rt.frame(0.0);
    let press = |rt: &mut Runtime<Gui>, key: &str| {
        let (x, y) = rt.find(key).unwrap_or_else(|| panic!("{key} is on screen"));
        click(rt, x, y);
        rt.frame(1.0 / 60.0);
    };

    press(&mut rt, "s2:0");
    assert_eq!(rt.state.selected, Some(one), "the innermost snippet opens");
    assert!(rt.find(&format!("diff-m{one}")).is_some() && rt.find(&format!("diff-m{two}")).is_some());
    assert!(rt.find(&format!("diff-m{three}")).is_none(), "the snippet around it isn't part of this one");

    press(&mut rt, &format!("diff-m{two}"));
    assert_eq!(rt.state.selected, Some(two), "a listed mutation can be picked");

    press(&mut rt, "s2:0");
    assert_eq!(rt.state.selected, Some(three), "a second click steps out, whichever mutation was picked");
    press(&mut rt, "s2:0");
    assert_eq!(rt.state.selected, None, "past the outermost, it closes");
    assert!(rt.find("diff").is_none());

    press(&mut rt, "s2:1");
    assert_eq!(rt.state.selected, Some(three), "only the outer span covers the rest of it");
}

#[test]
fn the_appearance_follows_the_system_until_the_switch_picks_one() {
    use rune::ColorScheme::{Dark, Light, System};
    let mut rt = runtime(demo_until(300, 15_000.0));
    assert_eq!(rt.state.scheme, System);
    assert!(crate::theme::is_dark(), "the system is dark");
    rt.set_system_dark(false);
    rt.frame(1.0 / 60.0);
    assert!(!crate::theme::is_dark(), "and now light");

    let press = |rt: &mut Runtime<Gui>| {
        let (x, y) = rt.find("scheme").expect("the appearance switch");
        click(rt, x, y);
        rt.frame(1.0 / 60.0);
        (rt.state.scheme, crate::theme::is_dark())
    };
    assert_eq!(press(&mut rt), (Light, false));
    assert_eq!(press(&mut rt), (Dark, true), "dark though the system is light");
    assert_eq!(press(&mut rt), (System, false), "back to the system's");
}

#[test]
fn the_status_bar_peeks_on_hover_and_opens_the_log_on_a_click() {
    use crate::log::Filter;
    use gui_model::notes::Stage;
    let mut model = RunModel::new();
    for raw in [
        r#"{"ev":"note","ms":1,"text":"  build up-to-date in 1.3s — reused X.dll"}"#,
        r#"{"ev":"phase","ms":2,"name":"sweep","state":"start"}"#,
        r#"{"ev":"note","ms":3,"text":"  ! lane 3: worker recycled","warn":true}"#,
    ] {
        model.apply(gui_model::parse_line(raw).unwrap().unwrap());
    }
    let mut rt = runtime(model);
    let (setup, sweep) = (Filter::Stage(Stage::Setup), Filter::Stage(Stage::Sweep));
    assert!(rt.find(&Filter::Warnings.key()).is_some(), "a warning has its own group");
    assert!(rt.find(&Filter::Stage(Stage::Report).key()).is_none(), "a stage with no notes has none");

    let (x, y) = rt.find(&setup.key()).unwrap();
    rt.pointer_move(x, y);
    for _ in 0..30 {
        rt.frame(1.0 / 60.0);
    }
    assert!(rt.find("peek").is_some(), "resting on a group shows its card");

    click(&mut rt, x, y);
    rt.frame(1.0 / 60.0);
    assert_eq!(rt.state.log, Some(setup));
    assert!(rt.find("log-row0").is_some() && rt.find("log-row1").is_none(), "only that stage's notes");
    assert!(rt.find("peek").is_none(), "the open drawer replaces the card");

    let (x, y) = rt.find(&sweep.key()).unwrap();
    click(&mut rt, x, y);
    assert_eq!(rt.state.log, Some(sweep), "another group switches the drawer");
    let (x, y) = rt.find(&sweep.key()).unwrap();
    click(&mut rt, x, y);
    assert_eq!(rt.state.log, None, "the same group again closes it");
}

/// The M0 stress test: 20,000 mutants with eight lanes churning, replayed 8x faster than real time (a few
/// hundred verdicts a second), timing each frame's CPU work: applying the lines, view, layout and commit.
/// `cargo test --release -p mutato-gui -- --ignored --nocapture frame_budget`
#[test]
#[ignore]
fn frame_budget_at_twenty_thousand_mutants() {
    let lines = gui_model::demo::run(20_000);
    let sweep_start = lines.iter().find(|l| matches!(l.event, gui_model::Event::Sweep { .. })).unwrap().ms;
    let mut rt = runtime(RunModel::new());
    let mut it = lines.into_iter().peekable();
    let speed: f64 = std::env::var("BENCH_SPEED").ok().and_then(|s| s.parse().ok()).unwrap_or(8.0);
    let mut clock = 0.0;
    let mut times = Vec::new();
    let mut verdicts = 0usize;
    let mut frames = 0;
    while it.peek().is_some() && frames < 60 * 30 {
        clock += 1000.0 / 60.0 * speed;
        let started = Instant::now();
        while let Some(l) = it.next_if(|l| l.ms <= clock) {
            if clock > sweep_start
                && matches!(l.event, gui_model::Event::Warm { state: gui_model::feed::WarmState::Done, .. })
            {
                verdicts += 1;
            }
            rt.update(|s, _| s.model.apply(l));
        }
        let pulse = (frames / 24) % 2 == 0;
        rt.update(|s, _| s.pulse = pulse);
        rt.frame(1.0 / 60.0);
        if clock > sweep_start {
            times.push(started.elapsed().as_secs_f64() * 1000.0);
        }
        frames += 1;
    }
    times.sort_by(f64::total_cmp);
    let pct = |p: f64| times[((times.len() as f64 * p) as usize).min(times.len() - 1)];
    let mean = times.iter().sum::<f64>() / times.len() as f64;
    let secs = times.len() as f64 / 60.0;
    println!(
        "20k mutants, {} sweep frames, {:.0} verdicts/s: frame cpu mean {mean:.2} ms, p50 {:.2}, p95 {:.2}, p99 {:.2}, max {:.2}",
        times.len(),
        verdicts as f64 / secs,
        pct(0.5),
        pct(0.95),
        pct(0.99),
        times.last().unwrap()
    );
    assert!(pct(0.95) < 16.7, "p95 frame over a 60 fps budget");
}
