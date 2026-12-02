namespace TaskMailbox.Tests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open IcedTasks
open TaskMailbox

/// Behaviour tests for return! in cancellableTask bodies. These replace the mailbox { } builder tests.
module TailCallTests =
    open TestHelpers

    let waitTime = 5000

    /// The stack size of the thread that runs the deep recursion test (1 MB).
    let smallStack = 1_000_000

    let rec spin n : CancellableTask<int> =
        cancellableTask { if n = 0 then return 42 else return! spin (n - 1) }

    let rec failsAt n : CancellableTask<string> =
        cancellableTask {
            do! Task.Yield()

            if n = 0 then
                failwith "late"

            return! failsAt (n - 1)
        }

    let rec resumeOffContextLoop n : CancellableTask<int> =
        cancellableTask {
            do! Task.Delay(20).ConfigureAwait(false)

            if n = 0 then
                return 1
            else
                return! resumeOffContextLoop (n - 1)
        }

    /// Runs `f` on a new thread with a 1 MB stack and returns its result.
    let onSmallStack (f: unit -> 'T) =
        let result = tcs<'T> ()

        let th =
            Thread(
                (fun () ->
                    try
                        result.SetResult(f ())
                    with e ->
                        result.SetException e
                ),
                smallStack
            )

        th.IsBackground <- true
        th.Start()
        result.Task

    /// Blocks on `computation` on a thread that has a single-threaded SynchronizationContext.
    /// Fails the test if the block does not end within waitTime.
    let blocksOnContext (computation: CancellableTask<int>) =
        task {
            let result = tcs<int * int> ()

            let th =
                Thread(fun () ->
                    try
                        let ctx = SingleThreadContext()
                        SynchronizationContext.SetSynchronizationContext ctx
                        let value = (computation CancellationToken.None).Result
                        result.SetResult(value, ctx.Posts)
                    with e ->
                        result.SetException e
                )

            th.IsBackground <- true
            th.Start()

            let! (value, posts) =
                Expect.completesWithin waitTime result.Task "Blocking on .Result should complete"

            th.Join()
            Expect.equal value 1 "Should return the result"
            Expect.equal posts 0 "Should not post to the SynchronizationContext"
        }

    [<Tests>]
    let tailCallTests =
        testList "CancellableTask tail calls" [
            testList "ReturnFrom" [
                // Pending until IcedTasks ships PR #90 (ReturnFromFinal)
                ptestCaseTask "Deep recursion does not grow the stack"
                <| fun () ->
                    task {
                        let! result =
                            Expect.completesWithin
                                waitTime
                                (onSmallStack (fun () ->
                                    (spin 1_000_000 CancellationToken.None).Result
                                ))
                                "Should complete"

                        Expect.equal
                            result
                            42
                            "Should run 1,000,000 synchronous tail calls on a 1 MB stack"
                    }

                testCaseTask "An exception from a tail callee reaches the caller"
                <| fun () ->
                    task {
                        let guarded =
                            cancellableTask {
                                try
                                    return! failsAt 5
                                with e ->
                                    return
                                        "caught "
                                        + e.Message
                            }

                        let! result =
                            Expect.completesWithin
                                waitTime
                                (guarded CancellationToken.None)
                                "Should complete"

                        Expect.equal result "caught late" "Should catch inside the try"
                    }
            ]

            testList "SynchronizationContext" [
                testCaseTask
                    "Blocking on .Result of a tail-recursive loop under a SynchronizationContext completes"
                <| fun () -> blocksOnContext (resumeOffContextLoop 3)
            ]

            testList "ExecutionContext" [
                testCaseTask "An AsyncLocal set in iteration n is visible in iteration n + 1"
                <| fun () ->
                    let local = AsyncLocal<int>()
                    let seen = ResizeArray<int>()

                    let rec loop n : CancellableTask<unit> =
                        cancellableTask {
                            seen.Add local.Value
                            local.Value <- n
                            do! Task.Yield()

                            if n < 3 then
                                return! loop (n + 1)
                        }

                    task {
                        local.Value <- -1

                        do!
                            Expect.completesWithin
                                waitTime
                                (loop 1 CancellationToken.None)
                                "Should complete"

                        Expect.equal
                            (List.ofSeq seen)
                            [
                                -1
                                1
                                2
                            ]
                            "Each iteration should see the value the iteration before it set"
                    }
            ]

            testList "Cancellation" [
                testCaseTask
                    "An already-cancelled token faults with OperationCanceledException and runs nothing"
                <| fun () ->
                    let count = ref 0

                    let rec loop n : CancellableTask<unit> =
                        cancellableTask {
                            Interlocked.Increment(&count.contents)
                            |> ignore

                            if n > 0 then
                                return! loop (n - 1)
                        }

                    task {
                        do!
                            Expect.completesWithin
                                waitTime
                                (Expect.throwsTaskT<OperationCanceledException>
                                    (fun () -> loop 3 (CancellationToken(true)) :> Task)
                                    "Should fault with OperationCanceledException")
                                "Should complete"

                        Expect.equal count.contents 0 "Should run nothing"
                    }

                testCaseTask
                    "A token cancelled in an iteration stops the loop before the callee runs"
                <| fun () ->
                    let count = ref 0
                    let cts = new CancellationTokenSource()

                    let rec loop n : CancellableTask<unit> =
                        cancellableTask {
                            Interlocked.Increment(&count.contents)
                            |> ignore

                            if n = 2 then
                                cts.Cancel()

                            if n < 5 then
                                return! loop (n + 1)
                        }

                    task {
                        use _ = cts

                        do!
                            Expect.completesWithin
                                waitTime
                                (Expect.throwsTaskT<OperationCanceledException>
                                    (fun () -> loop 1 cts.Token :> Task)
                                    "Should fault with OperationCanceledException")
                                "Should complete"

                        Expect.equal count.contents 2 "Should not run the callee after cancellation"
                    }
            ]

            testList "cancellableTask { } agents" [
                testCaseTask "Recursive loop drains a pre-queued backlog in order"
                <| fun () ->
                    task {
                        // Keep n small until IcedTasks ships PR #90: each return! is a bind today
                        let n = 100
                        let received = ResizeArray()
                        let completed = tcs<unit> ()

                        use mb =
                            new TaskMailboxProcessor<int>(fun inbox ->
                                let rec loop () =
                                    cancellableTask {
                                        let! msg = inbox.Receive()
                                        received.Add msg

                                        if msg = n - 1 then
                                            completed.SetResult()

                                        return! loop ()
                                    }

                                loop ()
                            )

                        for i in 0 .. n - 1 do
                            mb.Post i

                        mb.Start()
                        do! Expect.completesWithin waitTime completed.Task "Should receive all"

                        Expect.equal
                            (List.ofSeq received)
                            [ 0 .. n - 1 ]
                            "Should receive in arrival order"
                    }

                testCaseTask "Cancellation ends a recursive loop"
                <| fun () ->
                    task {
                        let received = tcs<unit> ()
                        let disposed = tcs<unit> ()
                        use cts = new CancellationTokenSource()

                        let mb =
                            new TaskMailboxProcessor<int>(
                                (fun inbox ->
                                    let rec loop () =
                                        cancellableTask {
                                            let! (_: int) = inbox.Receive()

                                            received.TrySetResult()
                                            |> ignore

                                            return! loop ()
                                        }

                                    cancellableTask {
                                        use _ = makeDisposable disposed.SetResult
                                        return! loop ()
                                    }
                                ),
                                cts.Token
                            )

                        mb.Start()
                        mb.Post 1
                        do! Expect.completesWithin waitTime received.Task "Should receive"

                        Expect.isFalse
                            disposed.Task.IsCompleted
                            "Should not dispose before cancellation"

                        cts.Cancel()
                        do! Expect.completesWithin waitTime disposed.Task "Should end and dispose"
                    }

                // Pending until IcedTasks ships PR #90 (ReturnFromFinal)
                ptestCaseTask
                    "Recursive loop does not retain memory per message"
                    (fun () ->
                        task {
                            let n = 200000
                            let batch = 100
                            let count = ref 0

                            use mb =
                                new TaskMailboxProcessor<int>(fun inbox ->
                                    let rec loop () =
                                        cancellableTask {
                                            let! (_: int) = inbox.Receive()

                                            Interlocked.Increment(&count.contents)
                                            |> ignore

                                            return! loop ()
                                        }

                                    loop ()
                                )

                            mb.Start()

                            let postBatch start =
                                for i in
                                    start .. start
                                             + batch
                                             - 1 do
                                    mb.Post i

                                let reachedBatch =
                                    SpinWait.SpinUntil(
                                        (fun () ->
                                            Volatile.Read(&count.contents) = start
                                                                             + batch
                                        ),
                                        waitTime
                                    )

                                Expect.isTrue reachedBatch "Should process the batch"

                            postBatch 0
                            let before = GC.GetTotalMemory true

                            for start in batch..batch .. n - 1 do
                                postBatch start

                            let retained =
                                GC.GetTotalMemory true
                                - before

                            Expect.isLessThan
                                retained
                                (int64 n
                                 * 20L)
                                $"Should not retain memory per message, retained {retained} bytes"
                        }
                    )
                |> testSequenced
            ]
        ]
