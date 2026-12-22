using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Pixiv_Viewer_WinUI.Models;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Pixiv_Viewer_WinUI.Services;

/// <summary>
/// 下载实现：作品整包进入持久化后台队列，按「并发下载数」以页为单位调度；
/// 支持暂停 / 继续 / 重试 / 取消 / 删除，并按设置写入 tags.txt。
/// 单图另存为仍走系统保存对话框。
/// </summary>
public sealed class DownloadService : IDownloadService
{
    private static readonly string[] ImageExtensions = { ".jpg", ".png", ".webp", ".gif" };

    private HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly List<DownloadTask> _tasks = new();
    private readonly object _taskGate = new();
    private readonly Dictionary<string, TaskRuntime> _runtimes = new();
    private readonly Queue<PageJob> _jobs = new();
    private readonly DispatcherQueue? _uiQueue = DispatcherQueue.GetForCurrentThread();

    private bool _tasksLoaded;
    private bool _schedulerRunning;
    private TaskCompletionSource? _newJobSignal;

    /// <summary>换用 Domain Fronting 时由 <see cref="AppServices"/> 替换。</summary>
    public void SetHttpClient(HttpClient client) => _http = client;

    private static readonly string TaskFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PixivViewer",
        "downloads.json");

    public DownloadService()
    {
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();

            // 上次退出时没跑完的任务统一转为已暂停，等用户手动继续。
            var changed = false;
            foreach (var task in _tasks.Where(t => t.State is DownloadState.Queued or DownloadState.Downloading))
            {
                task.State = DownloadState.Paused;
                task.BytesPerSecond = 0;
                changed = true;
            }

            if (changed)
            {
                SaveTasksLocked();
            }
        }
    }

    public string DownloadFolder
    {
        get
        {
            var configured = AppServices.Settings.DownloadFolder;
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Pixiv")
                : configured;
        }
    }

    // ---------------------------------------------------------------- 入队

    public DownloadEnqueueResult EnqueueIllustration(Illustration item)
        => EnqueueIllustrations(new[] { item });

    public DownloadEnqueueResult EnqueueIllustrations(IEnumerable<Illustration> items)
    {
        var result = new DownloadEnqueueResultMaker();
        var instantRuntimes = new List<TaskRuntime>();

        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();

            foreach (var item in items)
            {
                var urls = (item.OriginalUrls.Count > 0 ? item.OriginalUrls : item.PageUrls)
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .ToList();

                if (urls.Count == 0)
                {
                    result.NoUrls++;
                    continue;
                }

                if (_tasks.Any(t => t.IllustrationId == item.Id &&
                                    t.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused))
                {
                    result.Skipped++;
                    continue;
                }

                var folder = Path.Combine(DownloadFolder, SanitizeFileName($"{item.Id}_{item.Title}"));
                var tags = item.Tags
                    .Select(t => CleanTagName(t.Name))
                    .Where(t => t.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var task = new DownloadTask
                {
                    Id = Guid.NewGuid().ToString("N"),
                    IllustrationId = item.Id,
                    Title = item.Title,
                    AuthorName = item.Author?.Name ?? string.Empty,
                    PlaceholderSeed = item.Id,
                    ThumbnailUrl = item.ThumbnailUrl,
                    PageCount = urls.Count,
                    CurrentPage = 0,
                    State = DownloadState.Queued,
                    Progress = 0,
                    TargetPath = folder,
                    Urls = urls,
                    Tags = tags,
                    SaveTags = AppServices.Settings.DownloadSaveTags,
                };

                TaskRuntime runtime;
                try
                {
                    runtime = CreateRuntimeLocked(task, urls, folder);
                }
                catch (Exception)
                {
                    result.Failed++;
                    continue;
                }

                _tasks.Insert(0, task);
                result.Added++;

                if (runtime.PendingJobs == 0)
                {
                    instantRuntimes.Add(runtime);
                }
            }

            SaveTasksLocked();
        }

        foreach (var runtime in instantRuntimes)
        {
            _ = FinishRuntimeAsync(runtime);
        }

        if (result.Added > 0)
        {
            EnsureScheduler();
        }

        return new DownloadEnqueueResult
        {
            Added = result.Added,
            Skipped = result.Skipped,
            NoUrls = result.NoUrls,
            Failed = result.Failed,
        };
    }

    private sealed class DownloadEnqueueResultMaker
    {
        public int Added;
        public int Skipped;
        public int NoUrls;
        public int Failed;
    }

    // ---------------------------------------------------------------- 队列调度

    private void EnsureScheduler()
    {
        lock (_taskGate)
        {
            if (_schedulerRunning)
            {
                return;
            }

            _schedulerRunning = true;
        }

        _ = Task.Run(SchedulerLoopAsync);
    }

    /// <summary>
    /// 单调度循环：每次按当前「并发下载数」把队列里的页任务发出去，等任一在跑任务结束或来新任务后再补位。
    /// 这样并发上限是全局的，运行时改设置也会在下一轮补位时生效。
    /// </summary>
    private async Task SchedulerLoopAsync()
    {
        var running = new List<Task>();

        while (true)
        {
            var batch = new List<PageJob>();
            TaskCompletionSource? signal;

            lock (_taskGate)
            {
                var desired = Math.Clamp(AppServices.Settings.DownloadConcurrency, 1, 8);
                while (running.Count + batch.Count < desired && _jobs.Count > 0)
                {
                    batch.Add(_jobs.Dequeue());
                }

                signal = running.Count + batch.Count < desired
                    ? _newJobSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    : null;
            }

            foreach (var job in batch)
            {
                running.Add(ProcessJobAsync(job));
            }

            if (signal is not null)
            {
                var waits = new List<Task>(running) { signal.Task };
                await Task.WhenAny(waits).ConfigureAwait(false);
            }
            else
            {
                await Task.WhenAny(running).ConfigureAwait(false);
            }

            lock (_taskGate)
            {
                running.RemoveAll(t => t.IsCompleted);
                if (signal is not null && ReferenceEquals(_newJobSignal, signal))
                {
                    _newJobSignal = null;
                }
            }
        }
    }

    private async Task ProcessJobAsync(PageJob job)
    {
        var runtime = job.Runtime;
        var http = _http;

        bool shouldRun;
        lock (_taskGate)
        {
            shouldRun = runtime.Active && !runtime.Aborted && !runtime.Failed && !runtime.Cts.IsCancellationRequested;
            if (shouldRun && !runtime.Started)
            {
                runtime.Started = true;
                var task = runtime.Task;
                OnUi(() =>
                {
                    if (task.State == DownloadState.Queued)
                    {
                        task.State = DownloadState.Downloading;
                    }
                });
            }
        }

        if (!shouldRun)
        {
            DrainJob(runtime);
            return;
        }

        var temp = $"{job.Target}.{runtime.Token}.part";
        byte[]? bytes = null;
        Exception? error = null;

        try
        {
            bytes = await http.GetByteArrayAsync(job.Url, runtime.Cts.Token).ConfigureAwait(false);
            var directory = Path.GetDirectoryName(job.Target);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(temp, bytes, runtime.Cts.Token).ConfigureAwait(false);

            if (!runtime.Cts.IsCancellationRequested)
            {
                File.Move(temp, job.Target, overwrite: true);
            }
            else
            {
                bytes = null;
            }
        }
        catch (OperationCanceledException)
        {
            bytes = null;
        }
        catch (Exception ex)
        {
            bytes = null;
            error = ex;
        }

        if (bytes is null)
        {
            TryDeleteFile(temp);
        }

        var finalize = false;
        var drained = false;
        var failedNow = false;
        string? failureMessage = null;

        lock (_taskGate)
        {
            runtime.PendingJobs--;

            if (error is not null && runtime.Active && !runtime.Aborted && !runtime.Failed)
            {
                runtime.Failed = true;
                runtime.Active = false;
                try
                {
                    runtime.Cts.Cancel();
                }
                catch (Exception)
                {
                    // 忽略取消异常
                }

                failedNow = true;
                failureMessage = error.Message;
            }
            else if (bytes is not null && runtime.Active && !runtime.Aborted && !runtime.Failed)
            {
                runtime.CompletedPages++;
                runtime.BytesReceived += bytes.Length;

                var now = Stopwatch.GetTimestamp();
                var elapsed = (now - runtime.LastSampleTimestamp) / (double)Stopwatch.Frequency;
                if (elapsed >= 0.2)
                {
                    runtime.CurrentSpeed = (runtime.BytesReceived - runtime.LastSampleBytes) / elapsed;
                    runtime.LastSampleTimestamp = now;
                    runtime.LastSampleBytes = runtime.BytesReceived;
                }

                var progress = runtime.TotalPages > 0
                    ? runtime.CompletedPages * 100d / runtime.TotalPages
                    : 0;
                var completedPages = runtime.CompletedPages;
                var received = runtime.BytesReceived;
                var speed = runtime.CurrentSpeed;
                var task = runtime.Task;

                OnUi(() =>
                {
                    if (task.State != DownloadState.Downloading)
                    {
                        return;
                    }

                    task.Progress = progress;
                    task.CurrentPage = completedPages;
                    task.BytesReceived = received;
                    task.BytesPerSecond = speed;
                });
            }

            if (runtime.PendingJobs <= 0)
            {
                if (runtime.Active && !runtime.Aborted && !runtime.Failed)
                {
                    runtime.Active = false;
                    runtime.Finishing = true;
                    finalize = true;
                }
                else if (!runtime.Finishing)
                {
                    drained = true;
                }
            }
        }

        if (failedNow)
        {
            await OnUiAsync(() =>
            {
                lock (_taskGate)
                {
                    var task = runtime.Task;
                    if (runtime.Failed && _tasks.Contains(task) &&
                        task.State is DownloadState.Queued or DownloadState.Downloading)
                    {
                        task.State = DownloadState.Failed;
                        task.ErrorMessage = failureMessage;
                        task.BytesPerSecond = 0;
                        SaveTasksLocked();
                    }
                }
            }).ConfigureAwait(false);
        }

        if (drained)
        {
            lock (_taskGate)
            {
                if (!runtime.Finishing)
                {
                    RemoveRuntimeLocked(runtime);
                }
            }
        }

        if (finalize)
        {
            await FinishRuntimeAsync(runtime).ConfigureAwait(false);
        }
    }

    private void DrainJob(TaskRuntime runtime)
    {
        lock (_taskGate)
        {
            runtime.PendingJobs--;
            if (runtime.PendingJobs <= 0 && !runtime.Finishing)
            {
                RemoveRuntimeLocked(runtime);
            }
        }
    }

    private async Task FinishRuntimeAsync(TaskRuntime runtime)
    {
        var task = runtime.Task;

        try
        {
            if (task.SaveTags && task.Tags.Count > 0)
            {
                var aborted = false;
                lock (_taskGate)
                {
                    aborted = runtime.Aborted || runtime.Failed;
                }

                if (!aborted)
                {
                    Directory.CreateDirectory(task.TargetPath);
                    var tagsPath = Path.Combine(task.TargetPath, "tags.txt");
                    var temp = $"{tagsPath}.{runtime.Token}.part";
                    var content = string.Join(Environment.NewLine, task.Tags) + Environment.NewLine;
                    await File.WriteAllTextAsync(temp, content, new UTF8Encoding(false)).ConfigureAwait(false);

                    lock (_taskGate)
                    {
                        aborted = runtime.Aborted || runtime.Failed;
                    }

                    if (aborted)
                    {
                        TryDeleteFile(temp);
                    }
                    else
                    {
                        File.Move(temp, tagsPath, overwrite: true);
                    }
                }
            }

            var totalBytes = ComputeFolderBytes(task.TargetPath);

            lock (_taskGate)
            {
                if (runtime.Aborted || runtime.Failed)
                {
                    runtime.Finishing = false;
                    RemoveRuntimeLocked(runtime);
                    return;
                }
            }

            await OnUiAsync(() =>
            {
                lock (_taskGate)
                {
                    if (runtime.Aborted || runtime.Failed || !_tasks.Contains(task))
                    {
                        return;
                    }

                    task.State = DownloadState.Completed;
                    task.Progress = 100;
                    task.CurrentPage = task.PageCount;
                    task.TotalBytes = totalBytes;
                    task.BytesReceived = totalBytes;
                    task.BytesPerSecond = 0;
                    task.ErrorMessage = null;
                    SaveTasksLocked();
                }
            }).ConfigureAwait(false);

            lock (_taskGate)
            {
                runtime.Finishing = false;
                RemoveRuntimeLocked(runtime);
            }
        }
        catch (Exception ex)
        {
            var message = $"写入标签或统计文件失败：{ex.Message}";

            await OnUiAsync(() =>
            {
                lock (_taskGate)
                {
                    if (!runtime.Aborted && !runtime.Failed && _tasks.Contains(task))
                    {
                        runtime.Failed = true;
                        runtime.Active = false;
                        task.State = DownloadState.Failed;
                        task.ErrorMessage = message;
                        task.BytesPerSecond = 0;
                        SaveTasksLocked();
                    }
                }
            }).ConfigureAwait(false);

            lock (_taskGate)
            {
                runtime.Finishing = false;
                RemoveRuntimeLocked(runtime);
            }
        }
    }

    private TaskRuntime CreateRuntimeLocked(DownloadTask task, IReadOnlyList<string> urls, string folder)
    {
        Directory.CreateDirectory(folder);
        CleanupPartFilesLocked(folder, task.IllustrationId);

        var runtime = new TaskRuntime(task)
        {
            TotalPages = urls.Count,
            LastSampleTimestamp = Stopwatch.GetTimestamp(),
        };

        var pendingJobs = new List<PageJob>();

        for (var index = 0; index < urls.Count; index++)
        {
            var target = Path.Combine(folder, $"{task.IllustrationId}_p{index}{ExtensionFor(urls[index])}");

            if (File.Exists(target) && new FileInfo(target).Length > 0)
            {
                runtime.CompletedPages++;
                runtime.BytesReceived += new FileInfo(target).Length;
                continue;
            }

            pendingJobs.Add(new PageJob
            {
                Runtime = runtime,
                Url = urls[index],
                Target = target,
            });
        }

        foreach (var job in pendingJobs)
        {
            _jobs.Enqueue(job);
            runtime.PendingJobs++;
        }

        runtime.LastSampleBytes = runtime.BytesReceived;

        // 图片都已在磁盘上时，进度先按已有页数显示，稍后由 FinishRuntimeAsync 收尾。
        task.CurrentPage = runtime.CompletedPages;
        task.Progress = runtime.TotalPages > 0 ? runtime.CompletedPages * 100d / runtime.TotalPages : 0;
        task.BytesReceived = runtime.BytesReceived;
        task.TotalBytes = 0;
        task.BytesPerSecond = 0;
        task.ErrorMessage = null;

        _runtimes[task.Id] = runtime;

        lock (_taskGate)
        {
            _newJobSignal?.TrySetResult();
        }

        return runtime;
    }

    private void RemoveRuntimeLocked(TaskRuntime runtime)
    {
        if (_runtimes.TryGetValue(runtime.Task.Id, out var current) && ReferenceEquals(current, runtime))
        {
            _runtimes.Remove(runtime.Task.Id);
        }

        runtime.Completion.TrySetResult();
    }

    private static void CleanupPartFilesLocked(string folder, string illustrationId)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(folder, $"{illustrationId}_p*.part"))
            {
                TryDeleteFile(file);
            }

            foreach (var file in Directory.EnumerateFiles(folder, "tags.txt.*.part"))
            {
                TryDeleteFile(file);
            }
        }
        catch (Exception)
        {
            // 清理临时文件失败不影响下载
        }
    }

    // ---------------------------------------------------------------- 暂停 / 继续 / 取消 / 重试

    public Task<bool> PauseAsync(DownloadTask task, CancellationToken cancellationToken = default)
    {
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            var current = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (current is null || current.State is not (DownloadState.Queued or DownloadState.Downloading))
            {
                return Task.FromResult(false);
            }

            AbortRuntimeLocked(current);
            current.State = DownloadState.Paused;
            current.BytesPerSecond = 0;
            SaveTasksLocked();
            return Task.FromResult(true);
        }
    }

    public Task<bool> ResumeAsync(DownloadTask task, CancellationToken cancellationToken = default)
    {
        TaskRuntime? runtime;
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            var current = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (current is null || current.State != DownloadState.Paused)
            {
                return Task.FromResult(false);
            }

            runtime = QueueExistingTaskLocked(current);
            SaveTasksLocked();
        }

        if (runtime is not null)
        {
            if (runtime.PendingJobs == 0)
            {
                _ = FinishRuntimeAsync(runtime);
            }
            else
            {
                EnsureScheduler();
            }
        }

        return Task.FromResult(true);
    }

    public async Task<bool> CancelAsync(DownloadTask task, CancellationToken cancellationToken = default)
    {
        TaskRuntime? runtime;
        string path;

        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            var current = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (current is null || current.State == DownloadState.Completed)
            {
                return false;
            }

            _tasks.Remove(current);
            path = current.TargetPath;
            _runtimes.TryGetValue(current.Id, out runtime);
            AbortRuntimeLocked(current);
            SaveTasksLocked();
        }

        if (runtime is not null)
        {
            await runtime.Completion.Task.ConfigureAwait(false);
        }

        DeleteWorkFolder(path);
        return true;
    }

    public Task<bool> RetryAsync(DownloadTask task, CancellationToken cancellationToken = default)
    {
        TaskRuntime? runtime;
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            var current = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (current is null || current.State != DownloadState.Failed || current.Urls.Count == 0)
            {
                return Task.FromResult(false);
            }

            runtime = QueueExistingTaskLocked(current);
            SaveTasksLocked();
        }

        if (runtime is not null)
        {
            if (runtime.PendingJobs == 0)
            {
                _ = FinishRuntimeAsync(runtime);
            }
            else
            {
                EnsureScheduler();
            }
        }

        return Task.FromResult(true);
    }

    private TaskRuntime QueueExistingTaskLocked(DownloadTask task)
    {
        task.State = DownloadState.Queued;
        task.ErrorMessage = null;
        task.BytesPerSecond = 0;

        var runtime = CreateRuntimeLocked(task, task.Urls, task.TargetPath);
        return runtime;
    }

    private void AbortRuntimeLocked(DownloadTask task)
    {
        if (!_runtimes.TryGetValue(task.Id, out var runtime))
        {
            return;
        }

        runtime.Active = false;
        runtime.Aborted = true;
        try
        {
            runtime.Cts.Cancel();
        }
        catch (Exception)
        {
            // 忽略取消异常
        }
    }

    // ---------------------------------------------------------------- 任务列表

    public Task<IReadOnlyList<DownloadTask>> GetTasksAsync(CancellationToken cancellationToken = default)
    {
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            return Task.FromResult<IReadOnlyList<DownloadTask>>(_tasks.ToList());
        }
    }

    /// <summary>首次访问时从磁盘恢复任务列表（下载记录跨进程保留）。</summary>
    private void EnsureTasksLoadedLocked()
    {
        if (_tasksLoaded)
        {
            return;
        }

        _tasksLoaded = true;

        try
        {
            if (!File.Exists(TaskFile))
            {
                return;
            }

            var json = File.ReadAllText(TaskFile);
            var list = System.Text.Json.JsonSerializer.Deserialize<List<DownloadTask>>(json);
            if (list is not null)
            {
                foreach (var task in list)
                {
                    task.Urls ??= new List<string>();
                    task.Tags ??= new List<string>();
                }

                _tasks.AddRange(list);
            }
        }
        catch (Exception)
        {
            // 记录损坏就当作空列表
        }
    }

    private void SaveTasksLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TaskFile)!);
            File.WriteAllText(TaskFile, System.Text.Json.JsonSerializer.Serialize(_tasks));
        }
        catch (Exception)
        {
            // 写盘失败不影响下载
        }
    }

    public async Task<bool> DeleteAsync(DownloadTask task, bool deleteFiles = true, CancellationToken cancellationToken = default)
    {
        TaskRuntime? runtime;
        string path;

        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            var current = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (current is null)
            {
                return false;
            }

            _tasks.Remove(current);
            path = current.TargetPath;
            _runtimes.TryGetValue(current.Id, out runtime);
            AbortRuntimeLocked(current);
            SaveTasksLocked();
        }

        if (runtime is not null)
        {
            await runtime.Completion.Task.ConfigureAwait(false);
        }

        if (deleteFiles)
        {
            DeleteWorkFolder(path);
        }

        return true;
    }

    public Task<bool> PauseAllAsync(CancellationToken cancellationToken = default)
    {
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            foreach (var task in _tasks.Where(t => t.State is DownloadState.Queued or DownloadState.Downloading))
            {
                AbortRuntimeLocked(task);
                task.State = DownloadState.Paused;
                task.BytesPerSecond = 0;
            }

            SaveTasksLocked();
            return Task.FromResult(true);
        }
    }

    public Task<bool> ResumeAllAsync(CancellationToken cancellationToken = default)
    {
        var toFinish = new List<TaskRuntime>();
        var anyQueued = false;

        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            // _tasks 新的在前，全部继续时按最早入队的先后顺序补进队列。
            foreach (var task in Enumerable.Reverse(_tasks).Where(t => t.State == DownloadState.Paused && t.Urls.Count > 0))
            {
                var runtime = QueueExistingTaskLocked(task);
                if (runtime.PendingJobs == 0)
                {
                    toFinish.Add(runtime);
                }
                else
                {
                    anyQueued = true;
                }
            }

            SaveTasksLocked();
        }

        foreach (var runtime in toFinish)
        {
            _ = FinishRuntimeAsync(runtime);
        }

        if (anyQueued)
        {
            EnsureScheduler();
        }

        return Task.FromResult(true);
    }

    public Task<bool> ClearCompletedAsync(CancellationToken cancellationToken = default)
    {
        lock (_taskGate)
        {
            EnsureTasksLoadedLocked();
            _tasks.RemoveAll(t => t.IsCompleted);
            SaveTasksLocked();
        }

        return Task.FromResult(true);
    }

    // ---------------------------------------------------------------- 另存为 / 目录

    public async Task<bool> SaveImageAsync(string url, string suggestedFileName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var picker = new FileSavePicker
        {
            SuggestedFileName = SanitizeFileName(suggestedFileName),
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };
        picker.FileTypeChoices.Add("图片", ImageExtensions.ToList());

        // WinUI 3 桌面应用必须把 picker 绑到窗口句柄，否则会抛 COM 异常。
        if (App.MainWindow is not null)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }

        var file = await picker.PickSaveFileAsync();
        if (file is null)
        {
            return false;
        }

        var bytes = await _http.GetByteArrayAsync(url, cancellationToken);
        await FileIO.WriteBytesAsync(file, bytes);
        return true;
    }

    /// <summary>选择下载目录（设置页用）。</summary>
    public async Task<string?> PickDownloadFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");

        if (App.MainWindow is not null)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public Task<bool> OpenDownloadFolderAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(DownloadFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", DownloadFolder) { UseShellExecute = true });
            return Task.FromResult(true);
        }
        catch (Exception)
        {
            return Task.FromResult(false);
        }
    }

    // ---------------------------------------------------------------- 工具

    private void OnUi(Action action)
    {
        var queue = _uiQueue;
        if (queue is null || queue.HasThreadAccess)
        {
            action();
        }
        else
        {
            queue.TryEnqueue(() => action());
        }
    }

    private Task OnUiAsync(Action action)
    {
        var queue = _uiQueue;
        if (queue is null || queue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryEnqueue(() =>
            {
                try
                {
                    action();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }))
        {
            completion.TrySetResult();
        }

        return completion.Task;
    }

    private static long ComputeFolderBytes(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return 0;
            }

            return new DirectoryInfo(folder)
                .EnumerateFiles()
                .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .Sum(f => f.Length);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void DeleteWorkFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        try
        {
            var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(full) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Directory.Exists(full))
            {
                Directory.Delete(full, true);
            }
        }
        catch (Exception)
        {
            // 文件被占用时跳过
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 忽略临时文件清理失败
        }
    }

    private static string CleanTagName(string? name)
        => (name ?? string.Empty)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

    private static string ExtensionFor(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        var ext = Path.GetExtension(path);
        return ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) ? ext : ".jpg";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "pixiv" : cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    // ---------------------------------------------------------------- 内部类型

    private sealed class PageJob
    {
        public required TaskRuntime Runtime { get; init; }

        public required string Url { get; init; }

        public required string Target { get; init; }
    }

    private sealed class TaskRuntime
    {
        public TaskRuntime(DownloadTask task)
        {
            Task = task;
        }

        public DownloadTask Task { get; }

        public string Token { get; } = Guid.NewGuid().ToString("N");

        public CancellationTokenSource Cts { get; } = new();

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int TotalPages { get; init; }

        public int CompletedPages { get; set; }

        public int PendingJobs { get; set; }

        public long BytesReceived { get; set; }

        public long LastSampleBytes { get; set; }

        public long LastSampleTimestamp { get; set; }

        public double CurrentSpeed { get; set; }

        public bool Active { get; set; } = true;

        public bool Started { get; set; }

        public bool Aborted { get; set; }

        public bool Failed { get; set; }

        public bool Finishing { get; set; }
    }
}
