using System.Windows;
using System.Windows.Controls;

namespace TravelPetIntegration;

/// <summary>
/// 旅行扩展的设置面板，挂到 VPetLLM 设置窗口的「插件面板」子 Tab。
/// 开关直接决定 TravelSession 里的动作门控与事件推送。
/// </summary>
public partial class winTravelSettings : UserControl
{
    private readonly TravelPetPlugin _plugin;

    public winTravelSettings(TravelPetPlugin plugin)
    {
        InitializeComponent();
        _plugin = plugin;
        LoadSettings(plugin.GetSettings());
    }

    private void LoadSettings(TravelSettings settings)
    {
        Check_PushEvents.IsChecked = settings.PushEvents;
        Check_AutoChoose.IsChecked = settings.AutoChoose;
        Check_AllowDrive.IsChecked = settings.AllowDrive;
        Check_AllowBuy.IsChecked = settings.AllowBuy;
        Check_AllowUseItem.IsChecked = settings.AllowUseItem;
        Check_AllowOpenWindow.IsChecked = settings.AllowOpenWindow;
        Check_AllowBank.IsChecked = settings.AllowBank;
        Check_AllowStock.IsChecked = settings.AllowStock;
        Check_AllowStockAutoWatch.IsChecked = settings.AllowStockAutoWatch;
        Text_StockPollInterval.Text = settings.StockPollIntervalSeconds.ToString();
        Check_AllowSell.IsChecked = settings.AllowSell;
    }

    private void Button_Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Text_StockPollInterval.Text, out var intervalSeconds) ||
            intervalSeconds is < 1 or > TravelSettings.MaxStockPollIntervalSeconds)
        {
            MessageBox.Show($"盯盘轮询间隔请输入 1 到 {TravelSettings.MaxStockPollIntervalSeconds} 之间的整数（秒）。",
                "轮询间隔无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            Text_StockPollInterval.Focus();
            Text_StockPollInterval.SelectAll();
            return;
        }

        _plugin.ApplySettings(new TravelSettings
        {
            PushEvents = Check_PushEvents.IsChecked == true,
            AutoChoose = Check_AutoChoose.IsChecked == true,
            AllowDrive = Check_AllowDrive.IsChecked == true,
            AllowBuy = Check_AllowBuy.IsChecked == true,
            AllowUseItem = Check_AllowUseItem.IsChecked == true,
            AllowOpenWindow = Check_AllowOpenWindow.IsChecked == true,
            AllowBank = Check_AllowBank.IsChecked == true,
            AllowStock = Check_AllowStock.IsChecked == true,
            AllowStockAutoWatch = Check_AllowStockAutoWatch.IsChecked == true,
            StockPollIntervalSeconds = intervalSeconds,
            AllowSell = Check_AllowSell.IsChecked == true
        });
        MessageBox.Show("旅行设置已保存，立即生效。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Button_Reset_Click(object sender, RoutedEventArgs e)
    {
        LoadSettings(new TravelSettings());
        _plugin.ApplySettings(new TravelSettings());
    }
}
