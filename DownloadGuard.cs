using Microsoft.Web.WebView2.Core;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace DeWebPcShellPoc;

/// <summary>
/// Every WebView2 download is explicitly confirmed. Executable/script/HTML
/// types are highlighted as dangerous; nothing is opened automatically.
/// </summary>
public static class DownloadGuard
{
    private static readonly HashSet<string> RiskyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr",
        ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".jar", ".dll", ".lnk", ".reg", ".iso", ".img", ".apk",
        ".html", ".htm", ".svg", ".xhtml"
    };

    public static void Attach(CoreWebView2 core, string context)
    {
        core.DownloadStarting += (_, args) =>
        {
            var op = args.DownloadOperation;
            var uri = op.Uri ?? "";
            var name = "";
            try { name = Path.GetFileName(op.ResultFilePath ?? ""); } catch { }
            if (name.Length == 0)
            {
                try { name = Path.GetFileName(new Uri(uri).AbsolutePath); } catch { }
            }
            if (name.Length == 0) name = "(unknown)";

            // Bidi overrides (U+202E etc.) and zero-width/format characters can
            // render a hostile name as something else (e.g. "invoice‮fdp.exe"
            // shows as "invoiceexe.pdf"). Escape them for display and logs while
            // keeping the real name for extension/risk checks.
            var shownName = DisplayName(name);
            // Windows ignores trailing spaces/dots in extensions; strip them
            // before the risky-type check.
            var ext = Path.GetExtension(name.TrimEnd(' ', '.'));
            var risky = RiskyExtensions.Contains(ext);
            var shownUri = DisplayName(uri);
            if (shownUri.Length > 240)
            {
                var cut = shownUri[..240];
                if (char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
                shownUri = cut + "…";
            }
            var https = Uri.TryCreate(uri, UriKind.Absolute, out var u)
                        && string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            var message =
                "站点请求下载文件：\n\n" +
                "文件名：" + shownName +
                (shownName != name ? "（含隐藏格式控制字符，已转义显示）" : "") + "\n" +
                "真实扩展名：" + (ext.Length == 0 ? "（无）" : DisplayName(ext)) + "\n" +
                "来源：" + shownUri + "\n\n" +
                (risky ? "⚠ 这是可执行/脚本/网页类型，可能危害系统。\n\n" : "") +
                (https ? "" : "⚠ 不是 HTTPS 下载。\n\n") +
                "只在你信任该站点和文件时允许。";
            var safeUri = uri;
            try
            {
                if (Uri.TryCreate(uri, UriKind.Absolute, out var logUri))
                    safeUri = logUri.GetLeftPart(UriPartial.Path);
            }
            catch { }
            Log.Write($"download: request {context} {shownName} {safeUri}");
            var result = MessageBox.Show(
                message, "DeWEB 下载确认",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (result != MessageBoxResult.Yes)
            {
                args.Cancel = true;
                Log.Write("download: cancelled " + shownName);
            }
            else
            {
                Log.Write("download: allowed " + shownName + " risky=" + risky);
            }
        };
    }

    internal static string DisplayName(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        // Enumerate by Unicode scalar value, not by UTF-16 char: format
        // characters outside the BMP (e.g. U+E0041 TAG LATIN A) would be
        // missed by a char loop.
        foreach (var rune in name.EnumerateRunes())
        {
            var value = rune.Value;
            var invisible = (value >= 0x202A && value <= 0x202E)
                || (value >= 0x2066 && value <= 0x2069)
                || value is 0x200E or 0x200F or 0x061C
                    or 0x200B or 0x200C or 0x200D or 0xFEFF or 0x00AD;
            var cat = Rune.GetUnicodeCategory(rune);
            if (invisible || cat is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.OtherNotAssigned)
                sb.Append("\\u").Append(value.ToString(value <= 0xFFFF ? "X4" : "X8"));
            else
                sb.Append(rune.ToString());
        }
        return sb.ToString();
    }
}
