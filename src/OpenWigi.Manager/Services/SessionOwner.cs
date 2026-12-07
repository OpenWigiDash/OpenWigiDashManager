using System;
using System.Runtime.InteropServices;

namespace OpenWigi.Manager.Services;

/// <summary>
/// Diz se o manager está rodando com a conta de quem é dono desta sessão do Windows. Não é quando alguém usa
/// "Executar como administrador" numa conta comum e digita a senha de outra conta (um admin): o manager sobe
/// como esse admin dentro da sessão de outra pessoa, usa as pastas dele (o WebView2 briga com o manager dele
/// e mostra "não pode ler e gravar no diretório de dados") e o serviço passa a mostrar o nome dele na tela.
/// </summary>
public static class SessionOwner
{
    private const int WtsUserName = 5;
    private static readonly IntPtr CurrentServer = IntPtr.Zero;
    private const int CurrentSession = -1;

    /// <summary>A conta dona desta sessão, quando não é a do processo; null quando é a mesma ou não deu para saber.</summary>
    public static string? OtherOwner()
    {
        var owner = SessionUserName();
        if (string.IsNullOrEmpty(owner) || string.Equals(owner, Environment.UserName, StringComparison.OrdinalIgnoreCase))
            return null;
        return owner;
    }

    private static string? SessionUserName()
    {
        try
        {
            if (!WTSQuerySessionInformationW(CurrentServer, CurrentSession, WtsUserName, out var buffer, out _))
                return null;
            try
            {
                return Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
