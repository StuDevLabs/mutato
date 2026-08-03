module Caller

// Instantiates Lib.compose at int >> box. Under the swap the body becomes box >> int,
// which is a type error — but reported where?
let boxedInt: string -> obj = Lib.compose int box
