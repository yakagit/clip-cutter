using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ClipCutter.Core.Services;

namespace ClipCutter.Services;

public sealed record ShellOperationResult(bool Success, string? ErrorMessage = null);

public static partial class WindowsShellHelper
{
    public static ShellOperationResult RevealInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new ShellOperationResult(false, "Путь к файлу не указан.");

        try
        {
            var full = Path.GetFullPath(filePath);
            if (!File.Exists(full))
                return new ShellOperationResult(false, $"Файл не найден: {full}");

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{full}\"",
                UseShellExecute = true
            });
            return new ShellOperationResult(true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Shell", $"RevealInExplorer failed for '{filePath}'.", ex);
            return new ShellOperationResult(false, $"Не удалось открыть Проводник: {ex.Message}");
        }
    }

    public static ShellOperationResult OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return new ShellOperationResult(false, "Недопустимый адрес ссылки обновления.");
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
            return new ShellOperationResult(true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Shell", $"Failed to open external URL '{url}'.", ex);
            return new ShellOperationResult(false, $"Не удалось открыть браузер: {ex.Message}");
        }
    }

    /// <summary>
    /// Launches a SHA-256 verified Clip Cutter Inno Setup installer for in-place self-update.
    /// Installed copies update smoothly with /SILENT and auto-restart; portable copies open the standard wizard.
    /// </summary>
    public static ShellOperationResult LaunchUpdateInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath))
            return new ShellOperationResult(false, "Путь к установщику обновления не указан.");

        try
        {
            var full = Path.GetFullPath(installerPath);
            if (!File.Exists(full) || !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return new ShellOperationResult(false, $"Установщик обновления не найден: {full}");

            var appDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var isInstalledCopy = File.Exists(Path.Combine(appDir, "unins000.exe"));

            var args = isInstalledCopy
                ? $"/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS /DIR=\"{appDir}\""
                : "/CLOSEAPPLICATIONS /RESTARTAPPLICATIONS";

            AppLogger.Info("Updates", $"Launching verified installer '{full}' (installedCopy={isInstalledCopy})...");
            Process.Start(new ProcessStartInfo
            {
                FileName = full,
                Arguments = args,
                UseShellExecute = true
            });
            return new ShellOperationResult(true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Updates", $"Failed to launch update installer '{installerPath}'.", ex);
            return new ShellOperationResult(false, $"Не удалось запустить установщик обновления: {ex.Message}");
        }
    }

    public static ShellOperationResult OpenFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return new ShellOperationResult(false, "Путь к папке не указан.");

        try
        {
            var full = Path.GetFullPath(folderPath);
            Directory.CreateDirectory(full);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{full}\"",
                UseShellExecute = true
            });
            return new ShellOperationResult(true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Shell", $"OpenFolder failed for '{folderPath}'.", ex);
            return new ShellOperationResult(false, $"Не удалось открыть папку: {ex.Message}");
        }
    }

    /// <summary>
    /// Places one or more file paths onto the Windows clipboard as CF_HDROP so Ctrl+V works directly
    /// in Explorer, Premiere, DaVinci, Vegas, Telegram, and Discord.
    /// </summary>
    public static ShellOperationResult CopyFileToClipboard(string filePath) =>
        string.IsNullOrWhiteSpace(filePath)
            ? new ShellOperationResult(false, "Путь к файлу не указан.")
            : CopyFilesToClipboard([filePath]);

    public static ShellOperationResult CopyFilesToClipboard(IReadOnlyList<string> filePaths)
    {
        if (!OperatingSystem.IsWindows())
            return new ShellOperationResult(false, "Копирование файлов в буфер поддерживается только в Windows.");

        if (filePaths is null || filePaths.Count == 0)
            return new ShellOperationResult(false, "Список файлов для копирования пуст.");

        var resolved = new List<string>(filePaths.Count);
        foreach (var raw in filePaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Shell", $"Invalid path for clipboard copy: '{raw}'.", ex);
                return new ShellOperationResult(false, $"Некорректный путь: {ex.Message}");
            }

            if (!File.Exists(full))
                return new ShellOperationResult(false, $"Файл не найден: {full}");

            resolved.Add(full);
        }

        if (resolved.Count == 0)
            return new ShellOperationResult(false, "Путь к файлу не указан.");

        var joined = string.Join("\0", resolved) + "\0\0";
        var pathBytes = Encoding.Unicode.GetBytes(joined);
        const int dropFilesSize = 20;
        var totalSize = dropFilesSize + pathBytes.Length;

        const uint gmemMoveable = 0x0002;
        const uint gmemZeroInit = 0x0040;
        const uint cfHdrop = 15;

        nint hGlobal = GlobalAlloc(gmemMoveable | gmemZeroInit, (nuint)totalSize);
        if (hGlobal == nint.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            AppLogger.Error("Shell", $"GlobalAlloc failed (Win32 error {err}).");
            return new ShellOperationResult(false, $"Не удалось выделить память для буфера обмена (код {err}).");
        }

        nint ptr = GlobalLock(hGlobal);
        if (ptr == nint.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            GlobalFree(hGlobal);
            AppLogger.Error("Shell", $"GlobalLock failed (Win32 error {err}).");
            return new ShellOperationResult(false, $"Не удалось заблокировать память буфера обмена (код {err}).");
        }

        try
        {
            Marshal.WriteInt32(ptr, 0, dropFilesSize);
            Marshal.WriteInt32(ptr, 4, 0);
            Marshal.WriteInt32(ptr, 8, 0);
            Marshal.WriteInt32(ptr, 12, 0);
            Marshal.WriteInt32(ptr, 16, 1);
            Marshal.Copy(pathBytes, 0, ptr + dropFilesSize, pathBytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (!TryOpenClipboardWithRetries(out var lastErr))
        {
            GlobalFree(hGlobal);
            AppLogger.Warn("Shell", $"OpenClipboard failed after retries (Win32 error {lastErr}).");
            return new ShellOperationResult(false, $"Буфер обмена занят другим приложением (код {lastErr}). Повторите попытку.");
        }

        try
        {
            if (!EmptyClipboard())
            {
                var err = Marshal.GetLastWin32Error();
                GlobalFree(hGlobal);
                AppLogger.Warn("Shell", $"EmptyClipboard failed (Win32 error {err}).");
                return new ShellOperationResult(false, $"Не удалось очистить буфер обмена (код {err}).");
            }

            if (SetClipboardData(cfHdrop, hGlobal) == nint.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                GlobalFree(hGlobal);
                AppLogger.Warn("Shell", $"SetClipboardData(CF_HDROP) failed (Win32 error {err}).");
                return new ShellOperationResult(false, $"Не удалось записать файл в буфер обмена (код {err}).");
            }

            // Ownership transfers to OS clipboard on success
            return new ShellOperationResult(true);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public static ShellOperationResult CopyTextToClipboard(string text)
    {
        if (!OperatingSystem.IsWindows())
            return new ShellOperationResult(false, "Копирование текста поддерживается только в Windows.");

        var bytes = Encoding.Unicode.GetBytes((text ?? string.Empty) + "\0");
        const uint gmemMoveable = 0x0002;
        const uint gmemZeroInit = 0x0040;
        const uint cfUnicodeText = 13;

        nint hGlobal = GlobalAlloc(gmemMoveable | gmemZeroInit, (nuint)bytes.Length);
        if (hGlobal == nint.Zero)
            return new ShellOperationResult(false, $"Не удалось выделить память (код {Marshal.GetLastWin32Error()}).");

        nint ptr = GlobalLock(hGlobal);
        if (ptr == nint.Zero)
        {
            GlobalFree(hGlobal);
            return new ShellOperationResult(false, $"GlobalLock error ({Marshal.GetLastWin32Error()}).");
        }

        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (!TryOpenClipboardWithRetries(out var lastErr))
        {
            GlobalFree(hGlobal);
            AppLogger.Warn("Shell", $"OpenClipboard (text) failed after retries (Win32 error {lastErr}).");
            return new ShellOperationResult(false, $"Буфер обмена занят другим приложением (код {lastErr}).");
        }

        try
        {
            EmptyClipboard();
            if (SetClipboardData(cfUnicodeText, hGlobal) == nint.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                GlobalFree(hGlobal);
                return new ShellOperationResult(false, $"Не удалось скопировать текст (код {err}).");
            }
            return new ShellOperationResult(true);
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool TryOpenClipboardWithRetries(out int lastError)
    {
        lastError = 0;
        const int maxAttempts = 10;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (OpenClipboard(nint.Zero))
                return true;

            lastError = Marshal.GetLastWin32Error();
            if (attempt < maxAttempts)
                Thread.Sleep(25 * attempt > 100 ? 100 : 25 * attempt);
        }
        return false;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalFree(nint hMem);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hWndNewOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetClipboardData(uint uFormat, nint hMem);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();
}
