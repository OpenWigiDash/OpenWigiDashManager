using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenWigi.Manager.Services;
using OpenWigi.Plugins;

namespace OpenWigi.Manager.Tray;

/// <summary>
/// Os avisos de atualização: toast do Windows (com botões) quando sai versão nova do Manager, quando plugins
/// instalados têm versão nova e quando aparece plugin novo na Loja, e o sino na bandeja enquanto houver algo para
/// atualizar. Sem toast (notificações desligadas), cai no balão da bandeja. Tudo na thread da UI.
/// </summary>
internal sealed class UpdateNotices
{
    private const string AppTag = "app-update";
    private const string PluginsTag = "plugin-updates";

    private readonly WindowsToasts _toasts;
    private readonly TrayIcon _tray;
    private readonly AppUpdates _app;
    private readonly PluginStore _store;
    private readonly Action<string?> _open;
    private readonly string? _logo;
    private bool _installing;

    /// <param name="post">Leva para a thread da UI (os serviços avisam de outra thread).</param>
    /// <param name="open">Abre a janela do Manager numa página.</param>
    public UpdateNotices(WindowsToasts toasts, TrayIcon tray, AppUpdates app, PluginStore store, Action<Action> post,
        Action<string?> open)
    {
        _toasts = toasts;
        _tray = tray;
        _app = app;
        _store = store;
        _open = open;
        using (var logo = typeof(UpdateNotices).Assembly.GetManifestResourceStream("OpenWigi.Manager.Web.openwigidash-256.png"))
        {
            if (logo is not null)
            {
                using var memory = new MemoryStream();
                logo.CopyTo(memory);
                _logo = toasts.SaveImage("openwigidash", memory.ToArray());
            }
        }
        app.Found += release => post(() => OnAppFound(release));
        app.Changed += () => post(OnAppChanged);
        store.Changed += () => post(Refresh);
        store.NewsFound += news => post(() => OnPluginNews(news));
        Refresh();
    }

    /// <summary>O sino e o item do menu da bandeja, com o total do que há para atualizar.</summary>
    private void Refresh()
    {
        var app = _app.Available is not null ? 1 : 0;
        var plugins = _store.UpdateCount;
        var fresh = _store.NewPlugins.Count;
        var total = app + plugins + fresh;
        var text = total == 1
            ? app == 1 ? "Versão nova do OpenWigiDash" : plugins == 1 ? "1 plugin com atualização" : "1 plugin novo na Loja"
            : $"{total} novidades para atualizar";
        _tray.SetPending(total, text, () => _open(app == 1 ? "/configuracoes" : "/loja"));
    }

    private void OnAppFound(AppRelease release)
    {
        Refresh();
        var shown = _toasts.Show(AppTag, $"OpenWigiDash {release.Version} disponível",
            [$"Você tem a {AppVersion.Display}. A atualização leva cerca de um minuto e o painel volta sozinho."], _logo,
            [new ToastButton("Atualizar agora", InstallApp, Primary: true), new ToastButton("Ver novidades", _app.OpenReleasePage)],
            () => _open("/configuracoes"));
        if (!shown)
            _tray.ShowNotice($"OpenWigiDash {release.Version} disponível", "Clique para ver as novidades em Configurações.",
                () => _open("/configuracoes"));
    }

    private void OnAppChanged()
    {
        Refresh();
        if (_installing && _app.DownloadProgress is { } progress)
            _toasts.UpdateProgress(AppTag, progress, $"{progress:P0}");
    }

    // O "Atualizar agora" do toast: o mesmo caminho do botão de Configurações (baixa, confere, o updater instala e reabre).
    private void InstallApp()
    {
        if (_installing)
            return;
        if (_app.Available is not { } release || !_app.CanInstall)
        {
            _open("/configuracoes");
            return;
        }
        _installing = true;
        _toasts.ShowProgress(AppTag, $"Baixando o OpenWigiDash {release.Version}", "Conferindo e instalando em seguida.", _logo,
            () => _open("/configuracoes"));
        _ = InstallAppAsync();
    }

    private async Task InstallAppAsync()
    {
        try
        {
            await _app.InstallAsync();
        }
        catch (Exception ex)
        {
            _toasts.Show(AppTag, "Não deu para atualizar o OpenWigiDash", [ex.Message], _logo,
                [new ToastButton("Tentar de novo", InstallApp, Primary: true), new ToastButton("Abrir Configurações", () => _open("/configuracoes"))],
                () => _open("/configuracoes"));
        }
        finally
        {
            _installing = false;
        }
    }

    private void OnPluginNews(PluginNews news)
    {
        Refresh();
        if (news.Updates.Count > 0)
        {
            var single = news.Updates.Count == 1 ? news.Updates[0] : null;
            var shown = _toasts.Show(PluginsTag,
                single is not null ? $"{single.Title} {single.Version} disponível" : $"{news.Updates.Count} plugins com versão nova",
                single is { LocalCopy: true }
                    ? [LocalCopyText(single), "Atualizar troca a cópia pela versão da Loja. O OpenWigiDash reabre para aplicar."]
                    : single is not null
                    ? ["Versão nova do plugin. O OpenWigiDash reabre para aplicar."]
                    : news.Updates.Select(u => u.LocalCopy ? $"{u.Title} {u.Version} (você tem uma cópia local)" : $"{u.Title} {u.Version}"),
                news.Updates.Select(u => u.IconFile).FirstOrDefault(f => f is not null) ?? _logo,
                [new ToastButton(single is not null ? "Atualizar" : "Atualizar todos", UpdatePlugins, Primary: true),
                    new ToastButton("Abrir a Loja", () => _open("/loja"))],
                () => _open("/loja"));
            if (!shown)
                _tray.ShowNotice(single is not null ? $"{single.Title} {single.Version} disponível" : $"{news.Updates.Count} plugins com versão nova",
                    "Clique para abrir a Loja.", () => _open("/loja"));
        }

        // Plugin novo: um toast para cada (até dois); mais que isso vira um só.
        if (news.NewPlugins.Count > 2)
        {
            var names = string.Join(", ", news.NewPlugins.Select(p => p.Title));
            if (!_toasts.Show("plugin-new", $"{news.NewPlugins.Count} plugins novos na Loja", [names], _logo,
                    [new ToastButton("Ver na Loja", () => _open("/loja"), Primary: true), new ToastButton("Dispensar", () => { })],
                    () => _open("/loja")))
                _tray.ShowNotice($"{news.NewPlugins.Count} plugins novos na Loja", names, () => _open("/loja"));
            return;
        }
        foreach (var plugin in news.NewPlugins)
        {
            var route = $"/loja?busca={Uri.EscapeDataString(plugin.Id)}";
            if (!_toasts.Show($"plugin-new-{plugin.Id}", $"Novo plugin: {plugin.Title}",
                    string.IsNullOrWhiteSpace(plugin.Description) ? [] : [plugin.Description], plugin.IconFile ?? _logo,
                    [new ToastButton("Ver na Loja", () => _open(route), Primary: true), new ToastButton("Dispensar", () => { })],
                    () => _open(route), plugin.Official ? "Oficial · OpenWigiDash" : null))
                _tray.ShowNotice($"Novo plugin: {plugin.Title}", "Clique para ver na Loja.", () => _open(route));
        }
    }

    // Plugin copiado à mão (build local): a Loja não atualizava, então o aviso diz de onde vem a diferença.
    private static string LocalCopyText(PluginNewsItem item) => item.LocalVersion is { Length: > 0 } local
        ? $"Você tem uma cópia local ({local}), fora da Loja, e ela não recebe atualização."
        : "Você tem uma cópia local, fora da Loja, e ela não recebe atualização.";

    // "Atualizar todos" do toast: instala as versões novas e oferece reabrir (plugin só troca com o Manager reaberto).
    private async void UpdatePlugins()
    {
        _toasts.ShowProgress(PluginsTag, "Atualizando os plugins", "Baixando e conferindo.", _logo, () => _open("/loja"));
        var errors = new List<string>();
        int done;
        try
        {
            done = await _store.UpdateAllAsync();
        }
        catch (Exception ex)
        {
            done = 0;
            errors.Add(ex.Message);
        }
        if (errors.Count > 0)
        {
            _toasts.Show(PluginsTag, "Não deu para atualizar os plugins", errors, _logo,
                [new ToastButton("Abrir a Loja", () => _open("/loja"), Primary: true)], () => _open("/loja"));
            return;
        }
        _toasts.Show(PluginsTag, done == 1 ? "Plugin atualizado" : $"{done} plugins atualizados",
            ["Reabra o OpenWigiDash para usar a versão nova."], _logo,
            [new ToastButton("Reabrir agora", _store.RequestRestart, Primary: true), new ToastButton("Depois", () => { })],
            () => _open("/loja"));
    }
}
