using Microsoft.Extensions.Logging.Abstractions;
using OpenWigi.Device.Protocol;
using OpenWigi.Host.Display;
using OpenWigi.Host.Layout;
using OpenWigi.Host.Plugins;
using OpenWigi.Host.Profiles;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Tests;

public sealed class ProfileTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openwigi-profile-tests", Guid.NewGuid().ToString("N"));
    private readonly List<IAsyncDisposable> _owned = [];

    private string Plugins => Path.Combine(_root, "Widgets");
    private string Data => Path.Combine(_root, "Data");

    public Task InitializeAsync()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var repo = AppContext.BaseDirectory[..AppContext.BaseDirectory.IndexOf($"{Path.DirectorySeparatorChar}tests{Path.DirectorySeparatorChar}", StringComparison.Ordinal)];
        var sample = Path.Combine(repo, "samples", "OpenWigi.Samples.Clock", "bin", configuration, "net10.0-windows");
        foreach (var file in Directory.GetFiles(sample, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(Plugins, "OpenWigi.Samples.Clock", Path.GetRelativePath(sample, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        // Painéis antes dos plugins: a ordem inversa da criação.
        for (var i = _owned.Count - 1; i >= 0; i--)
            await _owned[i].DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static readonly DeviceProfile Monitor = new()
    {
        Name = "Monitor 5\"", Kind = DeviceKind.Monitor, DeviceId = "janela-1", Width = 1280, Height = 400,
    };

    [Fact]
    public void Sem_arquivo_ha_so_o_perfil_da_WigiDash_com_os_dados_na_raiz()
    {
        var store = new ProfileStore(Data);

        var profile = Assert.Single(store.Load());
        Assert.Equal(ProfileStore.DefaultId, profile.Id);
        Assert.Same(GridGeometry.WigiDash, profile.CreateGrid());
        Assert.Equal(Data, store.DataDirectoryOf(profile));
        Assert.Equal(Path.Combine(Data, "profiles", Monitor.Id.ToString("N")), store.DataDirectoryOf(Monitor));
    }

    [Fact]
    public void Perfis_gravados_voltam_iguais()
    {
        var store = new ProfileStore(Data);
        store.Save([ProfileStore.Default, Monitor]);

        Assert.Equal([ProfileStore.Default, Monitor], store.Load());
        Assert.Contains("\"monitor\"", File.ReadAllText(store.Path), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Arquivo_ilegivel_volta_ao_perfil_da_WigiDash()
    {
        Directory.CreateDirectory(Data);
        File.WriteAllText(Path.Combine(Data, "profiles.json"), "{ não é json");

        Assert.Equal([ProfileStore.Default], new ProfileStore(Data).Load());
    }

    [Fact]
    public void Grade_do_monitor_sai_da_tela_e_colunas_que_nao_cabem_caem_na_que_cabe()
    {
        Assert.Equal((12, 5), (Monitor.CreateGrid().Columns, Monitor.CreateGrid().Rows));
        var fixedGrid = (Monitor with { Columns = 6, Rows = 2 }).CreateGrid();
        Assert.Equal((6, 2), (fixedGrid.Columns, fixedGrid.Rows));
        Assert.Equal(12, (Monitor with { Columns = 999, Rows = 5 }).CreateGrid().Columns);
        // WigiDash ignora tamanho e grade do arquivo.
        Assert.Same(GridGeometry.WigiDash, new DeviceProfile { Kind = DeviceKind.WigiDash, Width = 10, Columns = 3, Rows = 3 }.CreateGrid());
    }

    [Fact]
    public void Dispositivo_pega_o_perfil_com_o_id_dele_ou_o_primeiro_livre_do_tipo()
    {
        var a = new DeviceProfile { Name = "A", Kind = DeviceKind.WigiDash };
        var b = new DeviceProfile { Name = "B", Kind = DeviceKind.WigiDash, DeviceId = "SERIAL-B" };
        var c = new DeviceProfile { Name = "C", Kind = DeviceKind.WigiDash };
        DeviceProfile[] all = [a, b, c, Monitor];

        Assert.Same(b, ProfileStore.Match(all, DeviceKind.WigiDash, "serial-b"));
        Assert.Same(a, ProfileStore.Match(all, DeviceKind.WigiDash, "SERIAL-X"));
        Assert.Same(c, ProfileStore.Match(all, DeviceKind.WigiDash, "SERIAL-Y", new HashSet<Guid> { a.Id }));
        Assert.Null(ProfileStore.Match(all, DeviceKind.WigiDash, "SERIAL-Z", new HashSet<Guid> { a.Id, c.Id }));
        Assert.Null(ProfileStore.Match(all, DeviceKind.Phone, null));
    }

    [Fact]
    public void Widget_fora_da_WigiDash_abre_na_grade_maior()
    {
        var layout = new DashboardLayout();
        layout.Pages[0].Widgets.Add(new WidgetPlacement { WidgetId = Guid.NewGuid(), Column = 10, Row = 0, Size = WidgetSize.Small });
        var text = LayoutStore.Serialize(layout);

        Assert.Empty(LayoutStore.Parse(text).AllPlacements);
        Assert.Single(LayoutStore.Parse(text, Monitor.CreateGrid()).AllPlacements);
    }

    [Fact]
    public async Task Dois_paineis_dividem_os_plugins_e_cada_um_tem_sua_grade_e_seu_layout()
    {
        var plugins = await SharedPlugins.LoadAsync(Plugins, null, NullLoggerFactory.Instance);
        _owned.Add(plugins);
        var store = new ProfileStore(Data);
        var template = new DashboardOptions { PluginsDirectory = Plugins, DataDirectory = Data, SharedPlugins = plugins };

        var wigi = new DashboardHost(store.OptionsFor(ProfileStore.Default, template), new NullSink(), NullLoggerFactory.Instance);
        _owned.Add(wigi);
        var monitor = new DashboardHost(store.OptionsFor(Monitor, template), new NullSink(), NullLoggerFactory.Instance);
        _owned.Add(monitor);
        await wigi.StartAsync();
        await monitor.StartAsync();

        // Os mesmos objetos de widget: o plugin carregou uma vez.
        Assert.Empty(plugins.Catalog.Errors);
        Assert.Equal(wigi.AvailableWidgets.Select(w => w.Widget), monitor.AvailableWidgets.Select(w => w.Widget));
        Assert.Same(GridGeometry.WigiDash, wigi.Grid);
        Assert.Equal(12, monitor.Grid.Columns);

        // Cada perfil grava o seu layout, com instâncias próprias.
        Assert.True(File.Exists(Path.Combine(Data, "layout.json")));
        Assert.True(File.Exists(Path.Combine(store.DataDirectoryOf(Monitor), "layout.json")));
        Assert.NotEmpty(monitor.Layout.AllPlacements);
        Assert.Empty(wigi.Layout.AllPlacements.Select(p => p.InstanceId).Intersect(monitor.Layout.AllPlacements.Select(p => p.InstanceId)));
        Assert.All(monitor.Layout.AllPlacements, p => Assert.True(p.FitsIn(monitor.Grid)));

        // Fechar um painel não descarrega os plugins do outro.
        _owned.Remove(monitor);
        await monitor.DisposeAsync();
        Assert.NotEmpty(plugins.Catalog.Widgets);
        Assert.NotEmpty(wigi.AvailableWidgets);
    }

    private sealed class NullSink : IDisplaySink
    {
        public ValueTask WriteAsync(int page, int byteOffset, ReadOnlyMemory<byte> rgb565, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask ShowAsync(int page, Transition transition, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
