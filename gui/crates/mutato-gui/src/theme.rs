//! The window's colours and type. Dark only for now: a run is watched in a terminal's company.
//!
//! Lane colours come from a blue–violet–cyan–pink family chosen to stay clear of the verdict colours (green,
//! red, amber), so a running cell never reads as a result.

use gui_model::Status;
use gui_model::model::{Mutant, Runner};
use rune::Color;
use rune::tok::TextStyle;

fn hex(s: &str) -> Color {
    rune::color::hex(s).expect("a valid colour")
}

pub struct Palette {
    pub bg: Color,
    pub chrome: Color,
    pub panel: Color,
    pub panel2: Color,
    pub line: Color,
    pub fg: Color,
    pub dim: Color,
    pub faint: Color,
    pub code_bg: Color,
    pub pending: Color,
    pub nocov: Color,
    pub nocov_edge: Color,
    pub killed: Color,
    pub survived: Color,
    pub timeout: Color,
    pub cerr: Color,
    pub cold: Color,
    pub cold_stripe: Color,
    pub accent: Color,
    pub lanes: [Color; 8],
    pub keyword: Color,
    pub string: Color,
    pub number: Color,
    pub comment: Color,
    pub ty: Color,
    pub function: Color,
    pub removed: Color,
    pub added: Color,
}

thread_local! {
    static PALETTE: &'static Palette = Box::leak(Box::new(Palette {
        bg: hex("#0f1116"),
        chrome: hex("#12151c"),
        panel: hex("#151821"),
        panel2: hex("#1a1e29"),
        line: hex("#262b38"),
        fg: hex("#d7dbe6"),
        dim: hex("#8089a0"),
        faint: hex("#545c70"),
        code_bg: hex("#0c0e13"),
        pending: hex("#2a2f3c"),
        nocov: hex("#12141a"),
        nocov_edge: hex("#353b4a"),
        killed: hex("#2fa35f"),
        survived: hex("#e5484d"),
        timeout: hex("#e0a030"),
        cerr: hex("#6b5a86"),
        cold: hex("#6d7da8"),
        cold_stripe: hex("#dfe7ff"),
        accent: hex("#7fa8ff"),
        lanes: [
            hex("#4b8bff"),
            hex("#9a6bff"),
            hex("#2cc6e8"),
            hex("#ff5fcf"),
            hex("#b2b8ff"),
            hex("#7fdcff"),
            hex("#d58bff"),
            hex("#5ad1c9"),
        ],
        keyword: hex("#c792ea"),
        string: hex("#c3e88d"),
        number: hex("#f78c6c"),
        comment: hex("#5c6680"),
        ty: hex("#82aaff"),
        function: hex("#82aaff"),
        removed: hex("#ff8e8e"),
        added: hex("#7fe0a3"),
    }));
}

pub fn p() -> &'static Palette {
    PALETTE.with(|p| *p)
}

impl Palette {
    pub fn status(&self, s: Status) -> Color {
        match s {
            Status::Pending | Status::Unknown => self.pending,
            Status::Killed => self.killed,
            Status::Survived => self.survived,
            Status::Timeout => self.timeout,
            Status::NoCoverage => self.nocov_edge,
            Status::CompileError => self.cerr,
        }
    }

    /// A lane's colour; past eight lanes the hues repeat a little darker.
    pub fn lane(&self, lane: u32) -> Color {
        let c = self.lanes[lane as usize % self.lanes.len()];
        if lane as usize >= self.lanes.len() { c.brightness(0.75) } else { c }
    }

    /// What a mutant's cell shows: its runner's colour while it runs (brighter on the pulse), else its status.
    pub fn cell(&self, m: &Mutant, pulse: bool) -> Color {
        match m.running {
            Some(Runner::Lane(l)) => {
                let c = self.lane(l);
                if pulse { c.brightness(1.18) } else { c }
            }
            Some(Runner::Cold) => {
                if pulse {
                    self.cold_stripe
                } else {
                    self.cold
                }
            }
            None => match m.status {
                Status::NoCoverage => self.nocov,
                s => self.status(s),
            },
        }
    }

    /// The text colour that reads on a filled pill of `fill`.
    pub fn on(&self, fill: Color) -> Color {
        if fill.luminance() > 0.35 { hex("#0b0d12") } else { self.fg }
    }
}

pub const UI: TextStyle = TextStyle::new(12.0, 400.0);
pub const UI_BOLD: TextStyle = TextStyle::new(12.0, 600.0);
pub const SMALL: TextStyle = TextStyle::new(11.0, 400.0);
pub const CAPS: TextStyle = TextStyle::new(10.0, 600.0);
pub const MONO: TextStyle = TextStyle::new(11.5, 400.0).mono();
pub const MONO_SMALL: TextStyle = TextStyle::new(10.5, 400.0).mono();
pub const MONO_BIG: TextStyle = TextStyle::new(28.0, 700.0).mono();
pub const MONO_NUM: TextStyle = TextStyle::new(16.0, 600.0).mono();

/// Milliseconds as "12.4s" or "3m05s".
pub fn duration(ms: f64) -> String {
    let s = (ms / 1000.0).max(0.0);
    if s >= 60.0 {
        format!("{}m{:02}s", (s / 60.0).floor() as u64, (s % 60.0).floor() as u64)
    } else {
        format!("{s:.1}s")
    }
}

/// 12345 as "12,345".
pub fn thousands(n: impl Into<u64>) -> String {
    let s = n.into().to_string();
    let mut out = String::new();
    for (i, ch) in s.chars().enumerate() {
        if i > 0 && (s.len() - i) % 3 == 0 {
            out.push(',');
        }
        out.push(ch);
    }
    out
}
