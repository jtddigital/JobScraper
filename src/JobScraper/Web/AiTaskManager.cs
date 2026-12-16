using JobScraper.Matching;

namespace JobScraper.Web;

/// <summary>An AI run started from the web UI: its progress, log and outcome.</summary>
public sealed class AiTask(string kind, string title) : IAiProgress
{
    private readonly Lock _lock = new();
    private readonly List<string> _log = [];

    public string Id { get; } = Guid.NewGuid().ToString("n")[..8];
    public string Kind { get; } = kind;
    public string Title { get; } = title;
    public string State { get; set; } = "running"; // running, done, failed, cancelled
    public int Done { get; private set; }
    public int Total { get; private set; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }
    public AiRunResult? Result { get; set; }
    public string? Error { get; set; }
    public CancellationTokenSource Cancel { get; } = new();

    public void Log(string line)
    {
        lock (_lock)
        {
            _log.Add(line);
            if (_log.Count > 200) _log.RemoveRange(0, _log.Count - 200);
        }
    }

    public void Report(int done, int total)
    {
        Done = done;
        Total = total;
    }

    public object ToDto()
    {
        string[] log;
        lock (_lock) log = [.. _log];
        return new
        {
            id = Id, kind = Kind, title = Title, state = State, done = Done, total = Total, log,
            startedUtc = StartedUtc, finishedUtc = FinishedUtc, error = Error,
            failed = Result?.Failed, costUsd = Result?.CostUsd, usage = Result?.Usage, applyError = Result?.ApplyError,
            stoppedAfterFirstFailure = Result?.StoppedAfterFirstFailure ?? false,
        };
    }
}

/// <summary>Runs at most one AI task at a time for the web UI, in the background.</summary>
public sealed class AiTaskManager(ILogger<AiTaskManager> logger)
{
    private readonly Lock _lock = new();
    private AiTask? _current;

    public AiTask? Current
    {
        get { lock (_lock) return _current; }
    }

    /// <summary>Starts <paramref name="run"/> unless a task is already running (then throws InvalidOperationException).</summary>
    public AiTask Start(string kind, string title, Func<AiTask, CancellationToken, Task<AiRunResult>> run)
    {
        lock (_lock)
        {
            if (_current is { State: "running" }) throw new InvalidOperationException($"\"{_current.Title}\" is still running.");
            var task = new AiTask(kind, title);
            _current = task;
            _ = Task.Run(async () =>
            {
                try
                {
                    task.Result = await run(task, task.Cancel.Token);
                    task.State = task.Result.Cancelled ? "cancelled" : task.Result.StoppedAfterFirstFailure ? "failed" : "done";
                }
                catch (OperationCanceledException)
                {
                    task.State = "cancelled";
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "AI task {Title} failed", title);
                    task.Error = ex.Message;
                    task.State = "failed";
                }
                finally
                {
                    task.FinishedUtc = DateTime.UtcNow;
                }
            });
            return task;
        }
    }
}
