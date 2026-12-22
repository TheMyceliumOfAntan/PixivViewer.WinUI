using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pixiv_Viewer_WinUI.Models;
using Pixiv_Viewer_WinUI.Services;

namespace Pixiv_Viewer_WinUI.Views;

public sealed partial class DownloadsPage : Page
{
    private readonly List<DownloadTask> _all = new();
    private string _filter = "all";
    private bool _subscribed;

    public DownloadsPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        UnsubscribeTasks();
    }

    private async Task LoadAsync()
    {
        LoadingRing.IsActive = true;
        UnsubscribeTasks();

        try
        {
            var tasks = await AppServices.Downloads.GetTasksAsync();
            _all.Clear();

            if (tasks.Count == 0 && AppServices.Settings.UseSampleData)
            {
                _all.AddRange(SampleData.DownloadTasks);
            }
            else
            {
                _all.AddRange(tasks);
            }

            SubscribeTasks();
            UpdateSummary();
            ApplyFilter();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void SubscribeTasks()
    {
        foreach (var task in _all)
        {
            task.PropertyChanged += OnTaskPropertyChanged;
        }

        _subscribed = true;
    }

    private void UnsubscribeTasks()
    {
        if (!_subscribed)
        {
            return;
        }

        foreach (var task in _all)
        {
            task.PropertyChanged -= OnTaskPropertyChanged;
        }

        _subscribed = false;
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not DownloadTask task)
        {
            return;
        }

        if (e.PropertyName == nameof(DownloadTask.State))
        {
            UpdateSummary();
            if (_filter != "all")
            {
                ApplyFilter();
            }

            return;
        }

        if (e.PropertyName is nameof(DownloadTask.Progress)
            or nameof(DownloadTask.BytesReceived)
            or nameof(DownloadTask.TotalBytes)
            or nameof(DownloadTask.BytesPerSecond))
        {
            UpdateSummary();
        }
    }

    private void UpdateSummary()
    {
        var active = _all.Count(t => t.IsActive);
        var completed = _all.Count(t => t.IsCompleted);
        var failed = _all.Count(t => t.IsFailed);

        SummaryText.Text = _all.Count == 0
            ? "暂无任务"
            : $"{active} 进行中 · {completed} 已完成 · {failed} 失败";

        OverallBar.Value = _all.Count == 0 ? 0 : _all.Average(t => t.Progress);
    }

    private void ApplyFilter()
    {
        IEnumerable<DownloadTask> items = _filter switch
        {
            "active" => _all.Where(t => t.IsActive || t.State == DownloadState.Paused),
            "completed" => _all.Where(t => t.IsCompleted),
            "failed" => _all.Where(t => t.IsFailed),
            _ => _all,
        };

        var list = items.ToList();
        TaskList.ItemsSource = list;

        EmptyTitle.Text = _filter switch
        {
            "active" => "没有进行中的任务",
            "completed" => "还没有完成的任务",
            "failed" => "没有失败的任务",
            _ => "还没有下载任务",
        };
        EmptyMessage.Text = _filter == "all"
            ? "在作品详情页点击「下载」，任务会出现在这里，可随时暂停或继续。"
            : "切换上方的筛选条件看看其他任务。";

        EmptyState.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Subtitle.Text = $"共 {_all.Count} 个任务 · 保存到 {AppServices.Downloads.DownloadFolder}";
        FolderText.Text = $"保存到 {AppServices.Downloads.DownloadFolder}";
    }

    private void OnFilterChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string filter)
        {
            _filter = filter;
            ApplyFilter();
        }
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e) => await ToggleAsync(sender, isPause: true);

    private async void OnResumeClick(object sender, RoutedEventArgs e) => await ToggleAsync(sender, isPause: false);

    private async Task ToggleAsync(object sender, bool isPause)
    {
        if ((sender as FrameworkElement)?.Tag is not DownloadTask task)
        {
            return;
        }

        if (isPause)
        {
            await AppServices.Downloads.PauseAsync(task);
        }
        else
        {
            await AppServices.Downloads.ResumeAsync(task);
        }

        UpdateSummary();
        ApplyFilter();
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadTask task })
        {
            await AppServices.Downloads.RetryAsync(task);
            UpdateSummary();
            ApplyFilter();
        }
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DownloadTask task })
        {
            return;
        }

        if (!await AppServices.Downloads.DeleteAsync(task))
        {
            return;
        }

        task.PropertyChanged -= OnTaskPropertyChanged;
        _all.Remove(task);
        UpdateSummary();
        ApplyFilter();
        Subtitle.Text = $"已删除任务和文件：{task.Title}";
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DownloadTask task })
        {
            return;
        }

        if (!await AppServices.Downloads.CancelAsync(task))
        {
            return;
        }

        task.PropertyChanged -= OnTaskPropertyChanged;
        _all.Remove(task);
        UpdateSummary();
        ApplyFilter();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DownloadTask task)
        {
            return;
        }

        var path = task.TargetPath;
        try
        {
            // TargetPath 是作品文件夹：直接打开它
            if (!string.IsNullOrWhiteSpace(path) && System.IO.Directory.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe",
                    $"\"{path}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            // 兼容旧记录里存的是具体文件路径
            if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe",
                    $"/select,\"{path}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            if (System.IO.Directory.Exists(AppServices.Downloads.DownloadFolder))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe",
                    AppServices.Downloads.DownloadFolder)
                {
                    UseShellExecute = true,
                });
                Subtitle.Text = "找不到作品文件夹，已打开下载根目录";
                return;
            }

            Subtitle.Text = "找不到作品文件夹，可能已被移动或删除";
        }
        catch (Exception ex)
        {
            Subtitle.Text = $"打开失败：{ex.Message}";
        }
    }

    private async void OnPauseAllClick(object sender, RoutedEventArgs e)
    {
        await AppServices.Downloads.PauseAllAsync();
        UpdateSummary();
        ApplyFilter();
    }

    private async void OnResumeAllClick(object sender, RoutedEventArgs e)
    {
        await AppServices.Downloads.ResumeAllAsync();
        UpdateSummary();
        ApplyFilter();
    }

    private async void OnClearCompletedClick(object sender, RoutedEventArgs e)
    {
        await AppServices.Downloads.ClearCompletedAsync();
        foreach (var task in _all.Where(t => t.IsCompleted).ToList())
        {
            task.PropertyChanged -= OnTaskPropertyChanged;
            _all.Remove(task);
        }

        UpdateSummary();
        ApplyFilter();
    }

    private async void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var ok = await AppServices.Downloads.OpenDownloadFolderAsync();
        if (!ok)
        {
            Subtitle.Text = $"打开下载文件夹失败：{AppServices.Downloads.DownloadFolder}";
        }
    }
}
