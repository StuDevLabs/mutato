module HelloLib.Say

let add (a: int) (b: int) = a + b

// A multi-line expression, to see how range-based splicing will have to cope
// with the offside rule later (not exercised by the naive mutate mode).
let describe (n: int) =
    if n > 0 then
        "positive"
    else
        "non-positive"
