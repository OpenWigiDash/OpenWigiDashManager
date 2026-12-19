using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Microsoft.Win32;
using OpenWigi.Manager.Services;

namespace OpenWigi.Manager.Tray;

/// <summary>
/// Ícone da bandeja (assets/branding/tray). O ponto no canto resume tudo o que este PC projeta e exibe: verde = todo
/// dispositivo conectado mostra o painel deste usuário e toda tela de outro PC recebe imagem; âmbar = algum precisa de
/// atenção (WigiDash com outra sessão, tela de outro PC sem conexão); cinza = nada mostrando (sem serviço ou sem
/// dispositivo). Celular pareado e desligado não conta. Há uma versão para a barra de tarefas escura e outra para a
/// clara, trocada quando o usuário muda o tema do Windows.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private readonly NotifyIcon _icon;
    private readonly AgentClient _agent;
    private readonly Action _onChanged;
    private readonly UserPreferenceChangedEventHandler _onTheme;
    private readonly Dictionary<string, Icon> _cache = [];
    private string? _shown;
    private readonly Func<IReadOnlyList<TrayDisplay>> _displays;
    private readonly ToolStripSeparator _devicesEnd = new();
    private readonly List<ToolStripItem> _deviceItems = [];
    private Action? _balloonClick;
    private readonly ToolStripMenuItem _pendingItem = new() { Visible = false };
    private readonly ToolStripSeparator _pendingEnd = new() { Visible = false };
    private int _pending;
    private string _pendingText = "";

    /// <param name="post">Leva a atualização para a thread da UI (o agente avisa de outra thread).</param>
    /// <param name="displays">As telas de outros PCs que este PC exibe (ligadas), com o estado de cada uma.</param>
    /// <param name="openRoute">Abre o manager numa página (o "Conexões..." do menu).</param>
    public TrayIcon(AgentClient agent, Action<Action> post, Action open, Action openPreview, Action exit,
        Func<IReadOnlyList<TrayDisplay>> displays, Action<string> openRoute)
    {
        _agent = agent;
        _displays = displays;
        _onChanged = () => post(Update);
        _onTheme = (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
                post(Update);
        };

        // Os cliques chegam pelo laço do WinForms. Levados para a thread da UI, um erro ao abrir uma janela
        // passa pelo tratamento do WPF em vez de cair na caixa de exceção do WinForms.
        var menu = new ContextMenuStrip();
        // "🔔 N atualizações...": só aparece quando há algo para atualizar (ver SetPending).
        _pendingItem.Click += (_, _) =>
        {
            if (_pendingClick is { } click)
                post(click);
        };
        _pendingItem.Font = new Font(menu.Font, FontStyle.Bold);
        menu.Items.Add(_pendingItem);
        menu.Items.Add(_pendingEnd);
        menu.Items.Add("Abrir o OpenWigiDash", null, (_, _) => post(open));
        menu.Items.Add("Prévia do aparelho", null, (_, _) => post(openPreview));
        menu.Items.Add("Conexões...", null, (_, _) => post(() => openRoute("/conexoes")));
        menu.Items.Add(_devicesEnd);
        menu.Items.Add("Sair", null, (_, _) => post(exit));
        // A lista dos dispositivos e das telas, com o estado de cada um, montada na hora de abrir.
        menu.Opening += (_, _) => FillDevices(menu);

        _icon = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                post(open);
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            var click = _balloonClick;
            _balloonClick = null;
            if (click is not null)
                post(click);
        };
        _icon.BalloonTipClosed += (_, _) => _balloonClick = null;
        // Assina antes de desenhar: o agente já está conectado e pode virar dono enquanto o ícone nasce. Com o
        // Update antes da assinatura, esse aviso se perdia e o ícone ficava cinza com o painel no aparelho.
        agent.Changed += _onChanged;
        SystemEvents.UserPreferenceChanged += _onTheme;
        Update();
    }

    public void ShowBalloon(string text)
    {
        _balloonClick = null;
        _icon.ShowBalloonTip(5000, "OpenWigiDash", text, ToolTipIcon.Warning);
    }

    /// <summary>Aviso informativo; um clique nele roda <paramref name="onClick"/> (na thread da UI).</summary>
    public void ShowNotice(string title, string text, Action onClick)
    {
        _balloonClick = onClick;
        _icon.ShowBalloonTip(10000, title, text, ToolTipIcon.Info);
    }

    private Action? _pendingClick;

    /// <summary>
    /// Há <paramref name="count"/> coisas para atualizar (Manager, plugins, plugin novo na Loja): o ícone ganha o sino e
    /// o menu, o item que abre <paramref name="onClick"/>. Zero tira os dois. Na thread da UI.
    /// </summary>
    public void SetPending(int count, string text, Action onClick)
    {
        _pending = count;
        _pendingText = text;
        _pendingClick = onClick;
        _pendingItem.Text = $"🔔 {text}...";
        _pendingItem.Visible = count > 0;
        _pendingEnd.Visible = count > 0;
        Update();
    }

    public void Dispose()
    {
        _agent.Changed -= _onChanged;
        SystemEvents.UserPreferenceChanged -= _onTheme;
        _icon.Visible = false;
        _icon.Dispose();
        foreach (var icon in _cache.Values)
            icon.Dispose();
        _cache.Clear();
    }

    /// <summary>As telas de outros PCs mudaram (conectou, caiu, abriu, fechou). Na thread da UI.</summary>
    public void Refresh() => Update();

    private void Update()
    {
        var status = _agent.Status;
        var items = Items();
        var ok = items.Count(i => i.State == TrayState.Ok);
        var attention = items.Count(i => i.State == TrayState.Attention);
        var state = attention > 0 ? TrayState.Attention : ok > 0 ? TrayState.Ok : TrayState.Idle;

        // Texto da dica: até 127 caracteres no Windows.
        var summary = items.Count == 0
            ? status != AgentStatus.NoService && _agent.Device.Reconnecting ? "reconectando ao aparelho" : Describe(status)
            : $"{items.Count} {(items.Count == 1 ? "tela" : "telas")}: {ok} ok" + (attention > 0 ? $", {attention} {(attention == 1 ? "precisa" : "precisam")} de atenção" : string.Empty);
        var text = $"OpenWigiDash {AppVersion.Display} — {summary}" + (_pending > 0 ? $" · {_pendingText}" : "");
        _icon.Text = text.Length > 127 ? text[..127] : text;

        var light = TaskbarIsLight();
        var name = ResourceName(state, light) + (_pending > 0 ? "+bell" : "");
        if (name == _shown)
            return;
        _icon.Icon = Load(name);
        _shown = name;
    }

    private string Describe(AgentStatus status) => status switch
    {
        AgentStatus.Owner => "mostrando o seu painel",
        AgentStatus.Waiting => _agent.Reason,
        AgentStatus.NoDevice => "aparelho desconectado",
        _ => "serviço não encontrado",
    };

    // Verde = tudo certo; âmbar = algum precisa de atenção; cinza = nada mostrando.
    internal static string ResourceName(TrayState state, bool light)
    {
        var file = state switch
        {
            TrayState.Ok => "owner",
            TrayState.Attention => "nodevice",
            _ => "waiting",
        };
        return $"tray-{file}-{(light ? "light" : "dark")}.ico";
    }

    // O que conta para a cor: as WigiDash conectadas do serviço, os dispositivos do próprio manager (monitor, aparelho
    // na rede conectado) e as telas de outros PCs ligadas. Dispositivo desligado ou celular fora do ar não conta.
    private List<TrayItem> Items()
    {
        var items = new List<TrayItem>();
        if (_agent.Status != AgentStatus.NoService)
        {
            foreach (var device in _agent.DeviceViews)
            {
                if (device.Local)
                    items.Add(new TrayItem(device.Name, "mostrando o seu painel", TrayState.Ok));
                else if (device.Entry.Connected)
                    items.Add(device.IsOwner
                        ? new TrayItem(device.Name, "mostrando o seu painel", TrayState.Ok)
                        : new TrayItem(device.Name, "com outra sessão ou PC bloqueado", TrayState.Attention));
            }
        }
        else
        {
            foreach (var device in _agent.DeviceViews.Where(d => d.Local))
                items.Add(new TrayItem(device.Name, "mostrando o seu painel", TrayState.Ok));
        }
        foreach (var display in _displays())
            items.Add(display.Live
                ? new TrayItem(display.Name, "recebendo a tela do outro PC", TrayState.Ok)
                : new TrayItem(display.Name, string.IsNullOrEmpty(display.Reason) ? "sem conexão" : display.Reason, TrayState.Attention));
        return items;
    }

    private void FillDevices(ContextMenuStrip menu)
    {
        foreach (var item in _deviceItems)
        {
            menu.Items.Remove(item);
            item.Dispose();
        }
        _deviceItems.Clear();
        var items = Items();
        if (items.Count == 0)
            return;
        var index = menu.Items.IndexOf(_devicesEnd);
        var separator = new ToolStripSeparator();
        menu.Items.Insert(index++, separator);
        _deviceItems.Add(separator);
        foreach (var item in items)
        {
            var mark = item.State == TrayState.Ok ? "●" : "▲";
            var entry = new ToolStripMenuItem($"{mark} {item.Name}: {item.Text}") { Enabled = false };
            menu.Items.Insert(index++, entry);
            _deviceItems.Add(entry);
        }
    }

    private sealed record TrayItem(string Name, string Text, TrayState State);

    // O NotifyIcon escolhe o tamanho certo (16, 20, 24, 32) de dentro do .ico conforme o DPI.
    private Icon Load(string name)
    {
        if (_cache.TryGetValue(name, out var cached))
            return cached;
        if (name.EndsWith("+bell", StringComparison.Ordinal))
        {
            var withBell = TrayBell.Draw(Load(name[..^5]), SystemInformation.SmallIconSize, name.Contains("-light", StringComparison.Ordinal));
            _cache[name] = withBell;
            return withBell;
        }
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream($"OpenWigi.Manager.Tray.{name}")
            ?? throw new InvalidOperationException($"Ícone da bandeja não embutido: {name}");
        var icon = new Icon(stream, SystemInformation.SmallIconSize);
        _cache[name] = icon;
        return icon;
    }

    /// <summary>Barra de tarefas clara? (SystemUsesLightTheme = 1). Na dúvida, escura.</summary>
    private static bool TaskbarIsLight()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue("SystemUsesLightTheme") is int value && value == 1;
    }
}

/// <summary>O resumo da bandeja.</summary>
public enum TrayState
{
    /// <summary>Nada mostrando: sem serviço ou sem dispositivo conectado.</summary>
    Idle,

    /// <summary>Todo dispositivo conectado e toda tela de outro PC estão certos.</summary>
    Ok,

    /// <summary>Algum dispositivo ou tela precisa de atenção.</summary>
    Attention,
}

/// <summary>Uma tela de outro PC que este PC exibe, para a bandeja.</summary>
public sealed record TrayDisplay(string Name, bool Live, string Reason);
