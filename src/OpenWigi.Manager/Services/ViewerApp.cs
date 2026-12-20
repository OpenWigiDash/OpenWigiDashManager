using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace OpenWigi.Manager.Services;

/// <summary>
/// O OpenWigiDash Viewer instalado neste PC (o app que mostra decks em janelas nos monitores). O manager não abre mais
/// janelas próprias de dispositivo: pede ao Viewer para mostrar o deck (<c>--add</c>), e ele guarda e abre sozinho.
/// </summary>
public static class ViewerApp
{
    /// <summary>Onde baixar o Viewer.</summary>
    public const string DownloadUrl = "https://github.com/OpenWigiDash/OpenWigiDash-Viewer/releases/latest";

    private const string ExeName = "OpenWigiDashViewer.exe";

    /// <summary>O exe do Viewer; null se ele não está instalado para este usuário.</summary>
    public static string? FindExe()
    {
        // O próprio Viewer grava onde está a cada vez que abre; o instalador põe por usuário em Programs.
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\OpenWigiDash\Viewer");
            if (key?.GetValue("ExePath") is string saved && File.Exists(saved))
                return saved;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "OpenWigiDash Viewer", ExeName);
        return File.Exists(installed) ? installed : null;
    }

    /// <summary>Pede ao Viewer para mostrar o deck do link (salva se for novo). false = Viewer não instalado ou não abriu.</summary>
    public static bool Show(string link, string name)
    {
        if (FindExe() is not { } exe)
            return false;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.ArgumentList.Add("--add");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add("--name");
            start.ArgumentList.Add(name);
            using var process = Process.Start(start);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }
}
