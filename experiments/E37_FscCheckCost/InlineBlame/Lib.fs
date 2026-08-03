module Lib

// The FsToolkit shape: an `inline` generic whose body holds the composition site.
// Swapping the operands here is generically well-typed — the conflict only appears
// where the function is INSTANTIATED, in another file.
let inline compose f g = f >> g
