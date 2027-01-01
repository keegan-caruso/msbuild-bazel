open System.Globalization

// Exercise the pinned FSharp.Core package's satellites from the app's output.
let core = typeof<int option>.Assembly
for language in [ "cs"; "de"; "es"; "fr"; "it"; "ja"; "ko"; "pl"; "pt-BR"; "ru"; "tr"; "zh-Hans"; "zh-Hant" ] do
    core.GetSatelliteAssembly(CultureInfo.GetCultureInfo(language)) |> ignore

printfn "FSHARP_RESULT=%d" (Arithmetic.increment 41)
