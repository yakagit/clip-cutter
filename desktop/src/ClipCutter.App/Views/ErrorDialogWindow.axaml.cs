using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClipCutter.Core.Services;
using ClipCutter.Services;

namespace ClipCutter.Views;

public partial class ErrorDialogWindow : Window
{
    private readonly string _rawReport;
    private readonly string _sanitizedReport;

    public ErrorDialogWindow()
        : this("Ошибка", "Произошла непредвиденная ошибка.", null)
    {
    }

    public ErrorDialogWindow(string title, string summary, Exception? exception)
    {
        InitializeComponent();

        TitleBlock.Text = title;
        SummaryBlock.Text = summary;

        var sb = new StringBuilder();
        sb.AppendLine($"Time: {DateTimeOffset.Now:O}");
        sb.AppendLine($"OS: {Environment.OSVersion}");
        sb.AppendLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Summary: {summary}");
        if (exception is not null)
        {
            sb.AppendLine();
            sb.AppendLine("=== Exception ===");
            sb.AppendLine(exception.ToString());
        }

        var recentLogs = AppLogger.GetRecentLogs(80);
        if (!string.IsNullOrWhiteSpace(recentLogs))
        {
            sb.AppendLine();
            sb.AppendLine("=== Recent Logs ===");
            sb.AppendLine(recentLogs);
        }

        _rawReport = sb.ToString();
        _sanitizedReport = SanitizeUserPaths(_rawReport);
        DetailsBox.Text = GetDisplayedReport();
    }

    private string GetDisplayedReport() =>
        AnonymizePathsCheckBox?.IsChecked == false ? _rawReport : _sanitizedReport;

    private static string SanitizeUserPaths(string text)
    {
        var result = text;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            result = result.Replace(localAppData, "<LOCALAPPDATA>", StringComparison.OrdinalIgnoreCase);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            result = result.Replace(appData, "<APPDATA>", StringComparison.OrdinalIgnoreCase);

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
            result = result.Replace(userProfile, "<USERPROFILE>", StringComparison.OrdinalIgnoreCase);

        result = Regex.Replace(result, @"([A-Za-z]:\\Users\\)[^\\/\r\n]+", "$1<user>", RegexOptions.IgnoreCase);
        return result;
    }

    private void OnAnonymizeChanged(object? sender, RoutedEventArgs e)
    {
        if (DetailsBox is not null)
            DetailsBox.Text = GetDisplayedReport();
    }

    private void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        var res = WindowsShellHelper.CopyTextToClipboard(GetDisplayedReport());
        if (res.Success)
        {
            CopyLogButton.Content = "✓ Лог скопирован";
            FeedbackBlock.Text = AnonymizePathsCheckBox?.IsChecked == false
                ? "Полный лог скопирован в буфер обмена"
                : "Обезличенный лог скопирован в буфер обмена";
        }
        else
        {
            FeedbackBlock.Text = res.ErrorMessage ?? "Не удалось скопировать лог";
        }
    }

    private void OnOpenLogsClick(object? sender, RoutedEventArgs e)
    {
        var res = WindowsShellHelper.OpenFolder(AppLogger.LogDirectory);
        if (!res.Success)
            FeedbackBlock.Text = res.ErrorMessage ?? "Не удалось открыть папку логов";
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
