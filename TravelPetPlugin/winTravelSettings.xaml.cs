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
        Check_AllowSell.IsChecked = settings.AllowSell;
    }

    private TravelSettings ReadPanel() => new()
    {
        PushEvents = Check_PushEvents.IsChecked == true,
        AutoChoose = Check_AutoChoose.IsChecked == true,
        AllowDrive = Check_AllowDrive.IsChecked == true,
        AllowBuy = Check_AllowBuy.IsChecked == true,
        AllowUseItem = Check_AllowUseItem.IsChecked == true,
        AllowOpenWindow = Check_AllowOpenWindow.IsChecked == true,
        AllowBank = Check_AllowBank.IsChecked == true,
        AllowStock = Check_AllowStock.IsChecked == true,
        AllowSell = Check_AllowSell.IsChecked == true
    };

    private void Button_Save_Click(object sender, RoutedEventArgs e)
    {
        _plugin.ApplySettings(ReadPanel());
        MessageBox.Show("旅行设置已保存，立即生效。", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Button_Reset_Click(object sender, RoutedEventArgs e)
    {
        LoadSettings(new TravelSettings());
        _plugin.ApplySettings(new TravelSettings());
    }
}
