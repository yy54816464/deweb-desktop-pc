using System.Windows;

namespace DeWebPcShellPoc;

public partial class SiteAuthWindow : Window
{
    public SiteAuthWindow(string origin, string method, string chain, string? siteUrl = null)
    {
        InitializeComponent();
        OriginText.Text = origin;
        MethodText.Text = method;
        ChainText.Text = chain;
        switch (method)
        {
            case "wallet_switchEthereumChain":
                IntroText.Text = "站点请求切换钱包网络。";
                AllowButton.Content = "允许切换";
                break;
            case "personal_sign":
            case "eth_signTypedData_v4":
                IntroText.Text = "站点请求使用你的钱包签名消息。签名内容会由 OKX 钱包确认。";
                AllowButton.Content = "允许签名";
                break;
            case "eth_sendTransaction":
                IntroText.Text = "站点请求发送交易。交易详情和最终确认由 OKX 钱包完成。";
                AllowButton.Content = "允许交易";
                break;
        }
        if (method == "wallet_switchEthereumChain")
            ChainText.Text = chain + " → 目标链由请求决定";
        if (!string.IsNullOrWhiteSpace(siteUrl)
            && !string.Equals(siteUrl, origin, StringComparison.OrdinalIgnoreCase))
            Title = "站点授权 · " + siteUrl[..Math.Min(siteUrl.Length, 80)];
    }

    private void Allow_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Deny_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
