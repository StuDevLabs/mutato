//! The window's colours and type, light and dark, after the docs site (mutato.dev/docs): Starlight's greys with
//! the brand green in dark, the cream paper in light, and the Night Owl code colours its code blocks use.
//!
//! Lane colours come from a blue–violet–cyan–pink family chosen to stay clear of the verdict colours (green,
//! red, amber), so a running cell never reads as a result.

use std::cell::Cell;

use gui_model::Status;
use gui_model::model::{Mutant, Runner};
use rune::tok::TextStyle;
use rune::{Color, ColorScheme};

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
    /// The wordmark: the docs' text accent.
    pub brand: Color,
    pub code_bg: Color,
    pub code_fg: Color,
    pub pending: Color,
    pub nocov: Color,
    pub nocov_edge: Color,
    pub killed: Color,
    pub survived: Color,
    pub timeout: Color,
    pub cerr: Color,
    pub cold: Color,
    pub cold_stripe: Color,
    /// What runs (the progress bar's running part, a running phase): a lane blue, never the brand green, which
    /// would read as killed.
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
    pub removed_bg: Color,
    pub added_bg: Color,
    /// Washed over a fill to mark hover and selection: white on dark, ink on light.
    pub tint: Color,
    pub shadow: Color,
    /// Text on a light fill, and on a dark one.
    ink: Color,
    paper: Color,
}

fn dark() -> Palette {
    Palette {
        bg: hex("#17181c"),
        chrome: hex("#23262f"),
        panel: hex("#1d1f25"),
        panel2: hex("#23262f"),
        line: hex("#353841"),
        fg: hex("#edeef3"),
        dim: hex("#888c96"),
        faint: hex("#5f636d"),
        brand: hex("#6fd07d"),
        code_bg: hex("#1b1c21"),
        code_fg: hex("#d6deeb"),
        pending: hex("#353841"),
        nocov: hex("#17181c"),
        nocov_edge: hex("#4a4e58"),
        killed: hex("#3fa34d"),
        survived: hex("#ff5a3c"),
        timeout: hex("#e7a94e"),
        cerr: hex("#7c6a9a"),
        cold: hex("#6d7da8"),
        cold_stripe: hex("#dfe7ff"),
        accent: hex("#82aaff"),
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
        string: hex("#ecc48d"),
        number: hex("#f78c6c"),
        comment: hex("#919f9f"),
        ty: hex("#ffcb8b"),
        function: hex("#82aaff"),
        removed: hex("#ff8e7a"),
        added: hex("#7fe08e"),
        removed_bg: hex("#862d27"),
        added_bg: hex("#1e5715"),
        tint: Color::WHITE,
        shadow: Color::BLACK.alpha(0.5),
        ink: hex("#17181c"),
        paper: hex("#edeef3"),
    }
}

fn light() -> Palette {
    Palette {
        bg: hex("#fef9ec"),
        chrome: hex("#fef4dc"),
        panel: hex("#fbf3de"),
        panel2: hex("#f0e7cf"),
        line: hex("#e2d9c4"),
        fg: hex("#23201c"),
        dim: hex("#6a6154"),
        faint: hex("#9d937f"),
        brand: hex("#2f8c3c"),
        code_bg: hex("#fffdf6"),
        code_fg: hex("#403f53"),
        pending: hex("#e3d8bd"),
        nocov: hex("#fffdf6"),
        nocov_edge: hex("#c4b99f"),
        killed: hex("#2f8c3c"),
        survived: hex("#e04a2f"),
        timeout: hex("#d08a1e"),
        cerr: hex("#8a75b0"),
        cold: hex("#6d7da8"),
        cold_stripe: hex("#b8c5ea"),
        accent: hex("#3d63d9"),
        lanes: [
            hex("#3374f0"),
            hex("#8455ec"),
            hex("#119ec2"),
            hex("#e046b8"),
            hex("#7a82f0"),
            hex("#38b0e0"),
            hex("#b45fe6"),
            hex("#22a39a"),
        ],
        keyword: hex("#8844ae"),
        string: hex("#984e4d"),
        number: hex("#aa0982"),
        comment: hex("#5f636f"),
        ty: hex("#3b61b0"),
        function: hex("#4876d6"),
        removed: hex("#b3261e"),
        added: hex("#1f7a2e"),
        removed_bg: hex("#ff9c8e"),
        added_bg: hex("#8ec77d"),
        tint: hex("#23201c"),
        shadow: hex("#23201c").alpha(0.18),
        ink: hex("#23201c"),
        paper: hex("#fffdf6"),
    }
}

thread_local! {
    static DARK: &'static Palette = Box::leak(Box::new(dark()));
    static LIGHT: &'static Palette = Box::leak(Box::new(light()));
    static IS_DARK: Cell<bool> = const { Cell::new(true) };
}

/// Picks the palette the view draws with: `scheme`, or the system's when it's `System`. The view calls it first
/// on every run, so a change of either redraws the whole window in the other palette.
pub fn use_scheme(scheme: ColorScheme, system_dark: bool) {
    let dark = match scheme {
        ColorScheme::System => system_dark,
        ColorScheme::Light => false,
        ColorScheme::Dark => true,
    };
    IS_DARK.with(|d| d.set(dark));
}

/// Whether the dark palette is in use; a `memo` that draws colours keys on it.
pub fn is_dark() -> bool {
    IS_DARK.with(Cell::get)
}

pub fn p() -> &'static Palette {
    if is_dark() { DARK.with(|p| *p) } else { LIGHT.with(|p| *p) }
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
        if fill.luminance() > 0.35 { self.ink } else { self.paper }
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
