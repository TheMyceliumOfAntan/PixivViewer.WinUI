using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Pixiv_Viewer_WinUI.Controls;
using Pixiv_Viewer_WinUI.Models;

namespace Pixiv_Viewer_WinUI.Services;

/// <summary>
/// 卡片右键菜单的统一处理（收藏 / 喜欢 / 下载），各列表页共用。
/// </summary>
public static class IllustrationActions
{
    public static async Task HandleAsync(IllustrationGrid grid, CardActionEventArgs e)
    {
        switch (e.Action)
        {
            case CardAction.Bookmark:
            case CardAction.Like:
                await ToggleBookmarkAsync(grid, e.Item, e.Action == CardAction.Like);
                break;

            case CardAction.Download:
                await DownloadAsync(grid, e.Item);
                break;
        }
    }

    public static async Task ToggleBookmarkAsync(IllustrationGrid grid, Illustration item, bool isPrivate)
    {
        var value = !item.IsBookmarked;
        bool ok;

        try
        {
            ok = await AppServices.Pixiv.SetBookmarkAsync(item.Id, value, isPrivate);
        }
        catch (Exception)
        {
            ok = false;
        }

        if (ok)
        {
            item.IsBookmarked = value;
            item.BookmarkIsPrivate = value && isPrivate;
        }

        grid.ShowToast(ok
            ? value
                ? isPrivate ? "已加入私密收藏（喜欢）" : "已收藏"
                : "已取消收藏"
            : "操作失败：请检查登录状态或网络");
    }

    public static Task DownloadAsync(IllustrationGrid grid, Illustration item)
    {
        try
        {
            var result = AppServices.Downloads.EnqueueIllustration(item);
            grid.ShowToast(result.Added > 0
                ? "已加入下载队列"
                : result.Skipped > 0
                    ? "已在下载队列中"
                    : result.Failed > 0 ? "加入下载队列失败：无法创建下载文件夹" : "下载失败：没有可用的图片地址");
        }
        catch (Exception ex)
        {
            grid.ShowToast($"加入下载队列失败：{ex.Message}");
        }

        return Task.CompletedTask;
    }

    public static Task EnqueueBatchAsync(IllustrationGrid grid, IReadOnlyList<Illustration> items)
    {
        try
        {
            var result = AppServices.Downloads.EnqueueIllustrations(items);
            if (result.Added > 0)
            {
                var message = $"已加入下载队列：{result.Added} 项";
                if (result.Skipped > 0)
                {
                    message += $"，跳过 {result.Skipped} 项已在队列中";
                }

                if (result.NoUrls > 0)
                {
                    message += $"，{result.NoUrls} 项无可用图片地址";
                }

                if (result.Failed > 0)
                {
                    message += $"，{result.Failed} 项入队失败";
                }

                grid.ShowToast(message);
            }
            else if (result.Skipped > 0)
            {
                grid.ShowToast("所选作品已在下载队列中");
            }
            else if (result.Failed > 0)
            {
                grid.ShowToast("加入下载队列失败：无法创建下载文件夹");
            }
            else
            {
                grid.ShowToast("下载失败：没有可用的图片地址");
            }
        }
        catch (Exception ex)
        {
            grid.ShowToast($"加入下载队列失败：{ex.Message}");
        }

        return Task.CompletedTask;
    }
}
