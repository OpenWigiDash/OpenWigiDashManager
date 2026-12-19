using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace OpenWigi.Manager.Services;

/// <summary>Um botão do toast. <paramref name="Primary"/> pinta de verde (o único destaque que o Windows deixa).</summary>
public sealed record ToastButton(string Label, Action OnClick, bool Primary = false);

/// <summary>
/// Notificações do Windows (toasts, que ficam na Central de Notificações) com botões. O app não é empacotado: ele se
/// registra em HKCU\Software\Classes\AppUserModelId com nome e ícone, como o Windows pede para apps Win32, e trata o
/// clique enquanto está aberto (o Manager fica na bandeja). Sem toast (Windows antigo, política, erro), devolve false
/// e quem chamou mostra o balão da bandeja.
/// </summary>
public sealed class WindowsToasts
{
    private readonly string _appId;
    private readonly Action<Action> _post;
    private readonly ToastNotifier? _notifier;
    // Os toasts mostrados nesta execução: segurar a referência é o que mantém o evento de clique vivo.
    private readonly Dictionary<string, ToastNotification> _shown = [];
    private readonly string _imageDirectory;

    /// <param name="appId">O AppUserModelID (ex.: OpenWigiDash.Manager).</param>
    /// <param name="displayName">O nome no alto do toast e em Configurações > Notificações.</param>
    /// <param name="iconPng">O ícone do app em PNG, para o alto do toast.</param>
    /// <param name="post">Leva o clique para a thread da UI (o Windows avisa de outra thread).</param>
    public WindowsToasts(string appId, string displayName, byte[] iconPng, Action<Action> post)
    {
        _appId = appId;
        _post = post;
        _imageDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenWigiDash", "Cache", "toast");
        try
        {
            Directory.CreateDirectory(_imageDirectory);
            var icon = Path.Combine(_imageDirectory, appId + ".png");
            File.WriteAllBytes(icon, iconPng);
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{appId}"))
            {
                key.SetValue("DisplayName", displayName);
                key.SetValue("IconUri", icon);
                key.SetValue("IconBackgroundColor", "00000000");
            }
            SetCurrentProcessExplicitAppUserModelID(appId);
            _notifier = ToastNotificationManager.CreateToastNotifier(appId);
            Available = _notifier.Setting == NotificationSetting.Enabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or ArgumentException)
        {
            _notifier = null;
        }
    }

    /// <summary>Dá para mostrar toast (o usuário não desligou as notificações do app nem do Windows).</summary>
    public bool Available { get; private set; }

    /// <summary>Uma imagem (PNG) para usar no toast: grava na pasta de cache e devolve o caminho.</summary>
    public string? SaveImage(string name, byte[] png)
    {
        try
        {
            var path = Path.Combine(_imageDirectory, name + ".png");
            File.WriteAllBytes(path, png);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Mostra (ou troca, pelo <paramref name="tag"/>) um toast. <paramref name="onClick"/> é o clique no corpo.
    /// false = não deu (o chamador usa o balão).
    /// </summary>
    public bool Show(string tag, string title, IEnumerable<string> lines, string? image, IReadOnlyList<ToastButton> buttons,
        Action? onClick, string? attribution = null) =>
        Push(tag, Build(title, lines, image, attribution, progress: false, buttons), buttons, onClick, data: null);

    /// <summary>Toast com barra de andamento (download). Depois, <see cref="UpdateProgress"/> com o mesmo tag.</summary>
    public bool ShowProgress(string tag, string title, string text, string? image, Action? onClick)
    {
        var data = new NotificationData { SequenceNumber = 1 };
        data.Values["value"] = "0";
        data.Values["status"] = text;
        data.Values["label"] = "";
        return Push(tag, Build(title, [], image, null, progress: true, []), [], onClick, data);
    }

    /// <summary>Atualiza a barra do toast de <see cref="ShowProgress"/> (0 a 1).</summary>
    public void UpdateProgress(string tag, double value, string label, string? status = null)
    {
        if (_notifier is null || !_shown.ContainsKey(tag))
            return;
        var data = new NotificationData();
        data.Values["value"] = Math.Clamp(value, 0, 1).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        data.Values["label"] = label;
        if (status is not null)
            data.Values["status"] = status;
        try
        {
            _notifier.Update(data, tag);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
        }
    }

    /// <summary>Tira o toast da tela e da Central (ex.: já atualizou por outro caminho).</summary>
    public void Remove(string tag)
    {
        _shown.Remove(tag);
        try
        {
            ToastNotificationManager.History.Remove(tag, "", _appId);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
        }
    }

    private bool Push(string tag, string xml, IReadOnlyList<ToastButton> buttons, Action? onClick, NotificationData? data)
    {
        if (_notifier is null)
            return false;
        try
        {
            Available = _notifier.Setting == NotificationSetting.Enabled;
            if (!Available)
                return false;
            var document = new XmlDocument();
            document.LoadXml(xml);
            var toast = new ToastNotification(document) { Tag = tag, Data = data };
            toast.Activated += (_, e) =>
            {
                var argument = (e as ToastActivatedEventArgs)?.Arguments ?? "";
                var action = argument.StartsWith("button:", StringComparison.Ordinal)
                    && int.TryParse(argument.AsSpan(7), out var index) && index >= 0 && index < buttons.Count
                        ? buttons[index].OnClick
                        : onClick;
                if (action is not null)
                    _post(action);
            };
            _shown[tag] = toast;
            _notifier.Show(toast);
            return true;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Build(string title, IEnumerable<string> lines, string? image, string? attribution, bool progress,
        IReadOnlyList<ToastButton> buttons)
    {
        var xml = new StringBuilder("<toast launch=\"body\" activationType=\"foreground\" useButtonStyle=\"true\"><visual><binding template=\"ToastGeneric\">");
        xml.Append("<text hint-maxLines=\"2\">").Append(Escape(title)).Append("</text>");
        // O Windows mostra até dois textos além do título: as linhas a mais vão juntas no segundo.
        var body = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (body.Count > 0)
            xml.Append("<text>").Append(Escape(string.Join("\n", body))).Append("</text>");
        if (image is not null)
            xml.Append("<image placement=\"appLogoOverride\" src=\"").Append(Escape(new Uri(image).AbsoluteUri)).Append("\"/>");
        if (attribution is not null)
            xml.Append("<text placement=\"attribution\">").Append(Escape(attribution)).Append("</text>");
        if (progress)
            xml.Append("<progress value=\"{value}\" status=\"{status}\" valueStringOverride=\"{label}\"/>");
        xml.Append("</binding></visual>");
        if (buttons.Count > 0)
        {
            xml.Append("<actions>");
            for (var i = 0; i < buttons.Count; i++)
            {
                xml.Append("<action content=\"").Append(Escape(buttons[i].Label)).Append("\" arguments=\"button:").Append(i)
                    .Append("\" activationType=\"foreground\"");
                if (buttons[i].Primary)
                    xml.Append(" hint-buttonStyle=\"Success\"");
                xml.Append("/>");
            }
            xml.Append("</actions>");
        }
        return xml.Append("</toast>").ToString();
    }

    private static string Escape(string text) => SecurityElement.Escape(text) ?? "";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);
}
