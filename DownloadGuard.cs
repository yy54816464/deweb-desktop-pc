using Microsoft.Web.WebView2.Core;
using System.IO;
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

            var ext = Path.GetExtension(name);
            var risky = RiskyExtensions.Contains(ext);
            var https = Uri.TryCreate(uri, UriKind.Absolute, out var u)
                        && string.Equals(u.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            var message =
                "站点请求下载文件：\n\n" +
                "文件名：" + name + "\n" +
                "来源：" + (uri.Length > 240 ? uri[..240] + "…" : uri) + "\n\n" +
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
            Log.Write($"download: request {context} {name} {safeUri}");
            var result = MessageBox.Show(
                message, "DeWEB 下载确认",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (result != MessageBoxResult.Yes)
            {
                args.Cancel = true;
                Log.Write("download: cancelled " + name);
            }
            else
            {
                Log.Write("download: allowed " + name + " risky=" + risky);
            }
        };
    }
}
