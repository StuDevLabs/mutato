module HelloCli.Program

[<EntryPoint>]
let main _ =
    printfn "add 2 3 = %d (%s)" (HelloLib.Say.add 2 3) (HelloLib.Say.describe 7)
    0
