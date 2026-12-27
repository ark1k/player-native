using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace MusicPlayerNative;

// 內嵌封面原圖下載：直接由歌曲檔案嘅標籤抽出原始圖片 bytes，
// 唔用縮圖/大封面快取，唔重新編碼，保留原格式同畫質。
// 入口：歌曲右鍵選單、專輯封面右鍵、右欄/底欄/全螢幕目前封面右鍵。
public partial class MainWindow
{
    private sealed record EmbeddedCoverImage(
        byte[] Bytes, string Extension, string FormatName);

    private sealed record EmbeddedCoverSearchResult(
        EmbeddedCoverImage? Image, Exception? Error);

    private void InitEmbeddedCoverDownloadMenus()
    {
        foreach (FrameworkElement element in new FrameworkElement[]
        {
            PanelCoverBorder, PanelCoverImage,
            NowCoverBorder, NowCoverImage,
            FsCoverImage, FsLyricsCoverImage, FsQueueCoverImage,
            XpNowCoverImage,
        })
        {
            element.ContextMenu = BuildCurrentCoverContextMenu();
            // 全螢幕/XP 封面外層 Border 冇 x:Name：右鍵撳中
            // placeholder 空位嗰陣，靠封面本身嗰層 Grid 一樣開到選單。
            // 只掛 Image 嘅父層 Grid，唔好擴散到成個面板/底欄。
            if (element is Image
                && VisualTreeHelper.GetParent(element) is Grid parent
                && parent.ContextMenu == null)
                parent.ContextMenu = BuildCurrentCoverContextMenu();
        }
    }

    private ContextMenu BuildCurrentCoverContextMenu()
    {
        var menu = new ContextMenu();
        var item = new MenuItem { Header = "下載內嵌封面原圖…" };
        item.Click += (_, _) =>
        {
            if (_current == null)
            {
                StatusText.Text = "未播放歌曲，無法下載內嵌封面";
                return;
            }
            _ = DownloadEmbeddedCoverAsync(_current);
        };
        menu.Items.Add(item);
        return menu;
    }

    // 專輯封面右鍵選單（MainWindow.xaml 模板入面）：ContextMenu
    // 唔喺視覺樹，DataContext 未必繼承到 AlbumBlock，靠
    // PlacementTarget 嘅 DataContext/Tag 攞返所屬專輯。
    private void AlbumCoverDownload_Click(object sender, RoutedEventArgs e)
    {
        AlbumBlock? block = null;
        if (sender is MenuItem item)
        {
            block = item.DataContext as AlbumBlock;
            if (block == null
                && item.Parent is ContextMenu menu
                && menu.PlacementTarget is FrameworkElement target)
                block = target.DataContext as AlbumBlock
                    ?? (target as Button)?.Tag as AlbumBlock;
        }
        if (block != null) _ = DownloadEmbeddedCoverAsync(block);
    }

    private Task DownloadEmbeddedCoverAsync(Track track)
    {
        string second = !string.IsNullOrWhiteSpace(track.Album)
            ? track.Album : track.Title;
        string baseName = string.IsNullOrWhiteSpace(track.Artist)
            ? second : $"{track.Artist} - {second}";
        return DownloadEmbeddedCoverAsync(
            new[] { track }, baseName,
            $"「{track.Title}」沒有內嵌封面。");
    }

    private Task DownloadEmbeddedCoverAsync(AlbumBlock block)
    {
        string baseName =
            string.IsNullOrWhiteSpace(block.Artist)
            || block.Artist == "多位歌手"
            || string.Equals(block.Artist, block.Album,
                StringComparison.OrdinalIgnoreCase)
                ? block.Album
                : $"{block.Artist} - {block.Album}";
        return DownloadEmbeddedCoverAsync(
            block.Tracks, baseName,
            $"「{block.Album}」的歌曲沒有內嵌封面。");
    }

    private async Task DownloadEmbeddedCoverAsync(
        IReadOnlyList<Track> candidates,
        string suggestedBaseName,
        string noCoverMessage)
    {
        // 同一檔案嘅 CUE 分曲只讀一次；專輯逐首試到有內嵌封面為止。
        var tracks = candidates
            .Where(t => !string.IsNullOrWhiteSpace(t.RealPath))
            .DistinctBy(t => t.RealPath,
                StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (tracks.Count == 0)
        {
            MessageBox.Show(this, noCoverMessage, "下載內嵌封面原圖",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StatusText.Text = "正在讀取內嵌封面…";
        EmbeddedCoverSearchResult result;
        try
        {
            result = await Task.Run(() =>
            {
                Exception? lastError = null;
                foreach (Track track in tracks)
                {
                    try
                    {
                        EmbeddedCoverImage? image =
                            ExtractEmbeddedCover(track.RealPath);
                        if (image != null)
                            return new EmbeddedCoverSearchResult(image, null);
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                    }
                }
                return new EmbeddedCoverSearchResult(null, lastError);
            });
        }
        catch (Exception ex)
        {
            result = new EmbeddedCoverSearchResult(null, ex);
        }

        if (result.Image == null)
        {
            // 單首歌讀取失敗要講明原因；專輯逐首試完都冇，
            // 就當成冇內嵌封面，唔好俾其中一首嘅錯誤嚇親。
            string message = tracks.Count == 1 && result.Error != null
                ? $"讀取內嵌封面失敗：{result.Error.Message}"
                : noCoverMessage;
            StatusText.Text = message;
            MessageBox.Show(this, message, "下載內嵌封面原圖",
                MessageBoxButton.OK,
                result.Error != null && tracks.Count == 1
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Information);
            return;
        }

        EmbeddedCoverImage cover = result.Image;
        var dlg = new SaveFileDialog
        {
            Title = "下載內嵌封面原圖",
            FileName = SanitizeCoverFileName(suggestedBaseName)
                + cover.Extension,
            DefaultExt = cover.Extension.TrimStart('.'),
            AddExtension = true,
            OverwritePrompt = true,
            ValidateNames = true,
            Filter = $"{cover.FormatName} 圖片|*{cover.Extension}|所有檔案|*.*",
        };
        string? initialDir = EmbeddedCoverInitialDirectory();
        if (initialDir != null) dlg.InitialDirectory = initialDir;
        if (dlg.ShowDialog(this) != true)
        {
            StatusText.Text = "已取消下載內嵌封面";
            return;
        }

        try
        {
            await File.WriteAllBytesAsync(dlg.FileName, cover.Bytes);
            string? dir = Path.GetDirectoryName(dlg.FileName);
            if (!string.IsNullOrWhiteSpace(dir))
                AppSettings.Set("embeddedCoverDownloadDir", dir);
            StatusText.Text =
                $"已下載內嵌封面原圖（{FormatFileSize(cover.Bytes.Length)}）："
                + Path.GetFileName(dlg.FileName);
        }
        catch (Exception ex)
        {
            string message = $"儲存內嵌封面失敗：{ex.Message}";
            StatusText.Text = message;
            MessageBox.Show(this, message, "下載內嵌封面原圖",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static EmbeddedCoverImage? ExtractEmbeddedCover(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("歌曲檔案不存在。", path);

        using var file = TagLib.File.Create(path);
        var pictures = (file.Tag.Pictures
                ?? Array.Empty<TagLib.IPicture>())
            // 跟顯示封面同一優先次序：FrontCover 先，其餘保持原次序。
            .OrderByDescending(
                p => p.Type == TagLib.PictureType.FrontCover);
        foreach (TagLib.IPicture picture in pictures)
        {
            // APIC 連結型圖片只存 URL，唔係原圖，唔可以當圖片下載。
            if (picture.MimeType == "-->") continue;
            byte[]? data = picture.Data?.Data;
            if (data is not { Length: > 0 }) continue;
            if (StartsWithAscii(data, "http")) continue;

            (string Extension, string FormatName)? format =
                DetectEmbeddedCoverFormat(data, picture.MimeType);
            if (format == null) continue;
            return new EmbeddedCoverImage(
                (byte[])data.Clone(),
                format.Value.Extension,
                format.Value.FormatName);
        }
        return null;
    }

    private static (string Extension, string FormatName)?
        DetectEmbeddedCoverFormat(byte[] data, string? mimeType)
    {
        // 先認檔案簽名，副檔名跟實際內容，唔信標籤寫錯嘅 MIME。
        if (StartsWithBytes(data, 0xFF, 0xD8, 0xFF))
            return (".jpg", "JPEG");
        if (StartsWithBytes(data,
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A))
            return (".png", "PNG");
        if (StartsWithAscii(data, "GIF87a")
            || StartsWithAscii(data, "GIF89a"))
            return (".gif", "GIF");
        if (data.Length >= 12
            && StartsWithAscii(data, "RIFF")
            && AsciiAt(data, 8, 4) == "WEBP")
            return (".webp", "WebP");
        if (data.Length >= 26 && StartsWithAscii(data, "BM")
            && data[6] == 0 && data[7] == 0
            && data[8] == 0 && data[9] == 0)
            return (".bmp", "BMP");
        if (StartsWithBytes(data, 0x49, 0x49, 0x2A, 0x00)
            || StartsWithBytes(data, 0x4D, 0x4D, 0x00, 0x2A))
            return (".tif", "TIFF");
        if (StartsWithBytes(data, 0x00, 0x00, 0x01, 0x00))
            return (".ico", "ICO");
        if (StartsWithBytes(data, 0xFF, 0x0A)
            || StartsWithBytes(data,
                0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x4C, 0x20,
                0x0D, 0x0A, 0x87, 0x0A))
            return (".jxl", "JPEG XL");
        if (data.Length >= 12 && AsciiAt(data, 4, 4) == "ftyp")
        {
            string brand = AsciiAt(data, 8, 4).Trim();
            if (brand is "avif" or "avis")
                return (".avif", "AVIF");
            if (brand is "heic" or "heix" or "hevc" or "hevx"
                or "mif1" or "mif2" or "msf1")
                return (".heic", "HEIC");
        }

        // 簽名唔喺上面清單嘅格式，先用標籤 MIME 決定副檔名，
        // 原始 bytes 照樣完整儲存。
        string mime = (mimeType ?? "").Split(';')[0]
            .Trim().ToLowerInvariant();
        return mime switch
        {
            "image/jpeg" or "image/jpg" => (".jpg", "JPEG"),
            "image/png" => (".png", "PNG"),
            "image/gif" => (".gif", "GIF"),
            "image/webp" => (".webp", "WebP"),
            "image/bmp" or "image/x-ms-bmp" => (".bmp", "BMP"),
            "image/tiff" => (".tif", "TIFF"),
            "image/avif" => (".avif", "AVIF"),
            "image/heic" or "image/heif" => (".heic", "HEIC"),
            "image/x-icon" or "image/vnd.microsoft.icon"
                => (".ico", "ICO"),
            "image/jxl" => (".jxl", "JPEG XL"),
            _ => null,
        };
    }

    private static bool StartsWithBytes(byte[] data, params byte[] prefix)
    {
        if (data.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
            if (data[i] != prefix[i]) return false;
        return true;
    }

    private static bool StartsWithAscii(byte[] data, string prefix)
        => AsciiAt(data, 0, prefix.Length) == prefix;

    private static string AsciiAt(byte[] data, int offset, int length)
    {
        if (offset < 0 || length < 0 || data.Length < offset + length)
            return "";
        return Encoding.ASCII.GetString(data, offset, length);
    }

    private static string SanitizeCoverFileName(string baseName)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        bool lastWasSpace = false;
        foreach (char c in baseName ?? "")
        {
            char safe = invalid.Contains(c) || char.IsControl(c)
                ? ' ' : c;
            if (char.IsWhiteSpace(safe))
            {
                if (lastWasSpace) continue;
                safe = ' ';
                lastWasSpace = true;
            }
            else lastWasSpace = false;
            sb.Append(safe);
        }
        string name = sb.ToString().Trim().Trim('.').Trim();
        if (name.Length == 0) name = "封面";
        else if (!name.EndsWith("封面", StringComparison.Ordinal))
            name += " 封面";
        if (name.Length > 140)
        {
            name = name[..140].Trim().Trim('.').Trim();
            if (name.Length > 0 && char.IsHighSurrogate(name[^1]))
                name = name[..^1].Trim();
        }
        return name.Length > 0 ? name : "封面";
    }

    private static string? EmbeddedCoverInitialDirectory()
    {
        string? saved = AppSettings.Get("embeddedCoverDownloadDir");
        if (!string.IsNullOrWhiteSpace(saved)
            && Directory.Exists(saved))
            return saved;
        string downloads = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile),
            "Downloads");
        if (Directory.Exists(downloads)) return downloads;
        string pictures = Environment.GetFolderPath(
            Environment.SpecialFolder.MyPictures);
        return Directory.Exists(pictures) ? pictures : null;
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture,
                $"{bytes / 1024.0:0.0} KB");
        return string.Create(CultureInfo.InvariantCulture,
            $"{bytes / 1024.0 / 1024.0:0.0} MB");
    }
}
