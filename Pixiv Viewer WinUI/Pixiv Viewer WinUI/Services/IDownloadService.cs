using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Pixiv_Viewer_WinUI.Models;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Pixiv_Viewer_WinUI.Services;

/// <summary>入队结果：新增 / 已在队列中跳过 / 无可用图片地址。</summary>
public sealed class DownloadEnqueueResult
{
    public int Added { get; init; }

    public int Skipped { get; init; }

    public int NoUrls { get; init; }

    public int Failed { get; init; }
}

/// <summary>
/// 下载任务管理契约（持久化队列 / 暂停 / 继续 / 取消 / 重试 / 清空 / 打开目录）+ 作品入队 / 单图另存为。
/// </summary>
public interface IDownloadService
{
    /// <summary>作品下载根目录。</summary>
    string DownloadFolder { get; }

    /// <summary>把一件作品加入下载队列（已在队列中的同作品跳过）。</summary>
    DownloadEnqueueResult EnqueueIllustration(Illustration item);

    /// <summary>批量把作品按顺序加入下载队列。</summary>
    DownloadEnqueueResult EnqueueIllustrations(IEnumerable<Illustration> items);

    /// <summary>弹出「另存为」对话框保存单张图片。</summary>
    Task<bool> SaveImageAsync(string url, string suggestedFileName, CancellationToken cancellationToken = default);

    /// <summary>弹出目录选择框（设置页配置下载路径用）。</summary>
    Task<string?> PickDownloadFolderAsync();

    Task<IReadOnlyList<DownloadTask>> GetTasksAsync(CancellationToken cancellationToken = default);

    Task<bool> PauseAsync(DownloadTask task, CancellationToken cancellationToken = default);

    Task<bool> ResumeAsync(DownloadTask task, CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(DownloadTask task, CancellationToken cancellationToken = default);

    Task<bool> RetryAsync(DownloadTask task, CancellationToken cancellationToken = default);

    /// <summary>删除任务（默认同时删除已下载的文件）。</summary>
    Task<bool> DeleteAsync(DownloadTask task, bool deleteFiles = true, CancellationToken cancellationToken = default);

    Task<bool> PauseAllAsync(CancellationToken cancellationToken = default);

    Task<bool> ResumeAllAsync(CancellationToken cancellationToken = default);

    Task<bool> ClearCompletedAsync(CancellationToken cancellationToken = default);

    Task<bool> OpenDownloadFolderAsync(CancellationToken cancellationToken = default);
}
