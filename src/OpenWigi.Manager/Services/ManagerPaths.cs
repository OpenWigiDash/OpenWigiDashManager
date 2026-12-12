using System;
using System.IO;
using OpenWigi.Host.Profiles;

namespace OpenWigi.Manager.Services;

/// <summary>
/// Onde o manager guarda os dados: <c>%AppData%\OpenWigiDash</c>. Os perfis (<c>profiles.json</c>), os aparelhos
/// pareados e as pastas dos perfis ficam sempre aqui, qualquer que seja o perfil aberto na WigiDash principal.
/// </summary>
public static class ManagerPaths
{
    public static string Data { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenWigiDash");

    /// <summary>A biblioteca de perfis.</summary>
    public static ProfileStore Profiles => new(Data);
}
