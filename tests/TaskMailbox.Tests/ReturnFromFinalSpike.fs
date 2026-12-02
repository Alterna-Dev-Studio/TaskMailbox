namespace TaskMailbox.Tests

open System.Threading
open System.Threading.Tasks
open Expecto
open IcedTasks

/// Spike for taiga #2744: with IcedTasks #90 on net10.0 and F# 10, a final return! in a plain
/// cancellableTask { } is a tail call, so a deep synchronous recursion fits on a small stack.
module ReturnFromFinalSpike =

    let rec spin n : CancellableTask<int> =
        cancellableTask { if n = 0 then return 42 else return! spin (n - 1) }

    /// Runs the computation to completion on a thread with a 1 MB stack and returns its result.
    let onSmallStack (computation: unit -> CancellableTask<int>) =
        let result =
            TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

        let th =
            Thread(
                (fun () ->
                    try
                        result.SetResult((computation () CancellationToken.None).Result)
                    with e ->
                        result.SetException e
                ),
                maxStackSize = 1_000_000
            )

        th.IsBackground <- true
        th.Start()
        result.Task

    [<Tests>]
    let returnFromFinalSpikeTests =
        testList "ReturnFromFinalSpike" [
            testCaseTask "A final return! in cancellableTask is a tail call on a 1 MB stack"
            <| fun () ->
                task {
                    let! result = onSmallStack (fun () -> spin 1_000_000)
                    Expect.equal result 42 "Should run 1,000,000 synchronous tail calls"
                }
        ]
