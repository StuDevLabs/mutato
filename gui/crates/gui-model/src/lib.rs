//! The data side of `mutato-gui`: the feed mutato writes (`docs/run-gui/FEED.md`) and the run model the
//! window draws, folded from it. No Rune here: Rune is pre-release, so its API moves, and everything that
//! isn't drawing stays where a Rune upgrade can't reach it.

pub mod demo;
pub mod feed;
pub mod model;
pub mod notes;
pub mod source;

pub use feed::{Event, Line, Status, parse_line};
pub use model::{RunModel, Runner, Tally};
