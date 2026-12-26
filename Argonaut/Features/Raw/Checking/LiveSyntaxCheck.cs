using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Checking;

namespace Argonaut.Features.Raw.Checking;

/// <summary>What a check found.</summary>
/// <param name="Language">The language checked against, as the user sees it.</param>
/// <param name="Problem">The first thing wrong; null when the document is valid.</param>
public sealed record SyntaxCheckResult(string Language, SyntaxProblem? Problem);

/// <summary>
/// Checks a document again whenever it changes, once the changes pause. Lives on the UI thread
/// and reads on the background, one read at a time: a change stops the read under way, whose
/// answer would be about text that is gone.
///
/// The reads go through the document's file, so whoever closes or unmaps that file first calls
/// <see cref="StopAndWaitAsync"/> or <see cref="StopAndWait"/>.
/// </summary>
internal sealed class LiveSyntaxCheck(IReadOnlyList<ISyntaxChecker> checkers, TimeSpan pause)
{
    private const int StartBytes = 256;

    private Func<(IByteSource Document, string? FileName)>? takeDocument;
    private int requests;
    private bool running;
    private CancellationTokenSource? readStopping;
    private Task<SyntaxCheckResult?> read = Task.FromResult<SyntaxCheckResult?>(null);

    /// <summary>The latest answer: null before the first, and for a document in no language that
    /// can be checked. While the next is worked out the last one stands.</summary>
    public SyntaxCheckResult? Result { get; private set; }

    /// <summary>A check has been asked for and has yet to answer.</summary>
    public bool IsChecking => this.takeDocument is not null;

    /// <summary>Raised on the UI thread when <see cref="Result"/> or <see cref="IsChecking"/>
    /// changes.</summary>
    public event EventHandler? Changed;

    /// <summary>The language a document would be checked against, or null for none.</summary>
    public string? LanguageOf(IByteSource document, string? fileName) => CheckerFor(document, fileName)?.DisplayName;

    /// <summary>Asks for a check once no more requests come for a moment.</summary>
    /// <param name="take">Gives the document as it is when the check starts, as a source later
    /// edits do not change, and its file's name.</param>
    public void Request(Func<(IByteSource Document, string? FileName)> take)
    {
        if (checkers.Count == 0)
            return;

        bool wasChecking = IsChecking;
        this.takeDocument = take;
        this.requests++;
        this.readStopping?.Cancel();
        if (!this.running)
            _ = RunAsync();
        if (!wasChecking)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops any check waiting, stops one reading and forgets the answer. Returns at
    /// once; the read may still be ending.</summary>
    public void RequestStop()
    {
        this.requests++;
        this.readStopping?.Cancel();
        Publish(null);
    }

    /// <summary><see cref="RequestStop"/>, returning once nothing is reading the document.</summary>
    public async Task StopAndWaitAsync()
    {
        RequestStop();
        try { await this.read; } catch { /* RunAsync has dealt with it */ }
    }

    /// <summary><see cref="StopAndWaitAsync"/> for a caller that cannot await. The read never
    /// needs the UI thread, so waiting for it there is safe.</summary>
    public void StopAndWait()
    {
        RequestStop();
        try { this.read.Wait(); } catch { /* RunAsync has dealt with it */ }
    }

    private async Task RunAsync()
    {
        this.running = true;
        try
        {
            while (this.takeDocument is not null)
            {
                int request = this.requests;
                await Task.Delay(pause);
                if (request != this.requests || this.takeDocument is not { } take)
                    continue;

                using var stopping = new CancellationTokenSource();
                this.readStopping = stopping;
                var (document, fileName) = take();
                this.read = Task.Run(() => Check(document, fileName, stopping.Token));
                SyntaxCheckResult? result = null;
                try
                {
                    result = await this.read;
                }
                catch (Exception)
                {
                    // Stopped, or the document could not be read, which the view itself reports.
                }
                finally
                {
                    this.readStopping = null;
                }

                if (request != this.requests)
                    continue;

                Publish(result);
            }
        }
        finally
        {
            this.running = false;
        }
    }

    private SyntaxCheckResult? Check(IByteSource document, string? fileName, CancellationToken stopping) =>
        CheckerFor(document, fileName) is { } checker
            ? new SyntaxCheckResult(checker.DisplayName, checker.FindProblem(document, stopping))
            : null;

    private ISyntaxChecker? CheckerFor(IByteSource document, string? fileName)
    {
        Span<byte> buffer = stackalloc byte[StartBytes];
        ReadOnlySpan<byte> start = buffer[..document.CopyTo(0, buffer)];
        if (start.StartsWith("\uFEFF"u8))
            start = start[3..];

        start = start.TrimStart(" \t\r\n"u8);
        if (start.IsEmpty)
            return null;

        foreach (var checker in checkers)
        {
            if (checker.Recognises(fileName, start))
                return checker;
        }

        return null;
    }

    /// <summary>Ends whatever was being checked with this answer.</summary>
    private void Publish(SyntaxCheckResult? result)
    {
        if (result == Result && !IsChecking)
            return;

        this.takeDocument = null;
        Result = result;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
