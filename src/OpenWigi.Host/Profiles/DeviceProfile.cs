using System.Text.Json;
using System.Text.Json.Serialization;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Profiles;

/// <summary>Tipo de dispositivo onde um perfil aparece.</summary>
public enum DeviceKind
{
    /// <summary>WigiDash no USB (ou a virtual, para teste). A grade é sempre a 10x8 da tela de 1016x592.</summary>
    WigiDash,

    /// <summary>Janela sem borda num monitor: a grade sai do tamanho da janela.</summary>
    Monitor,

    /// <summary>Celular pareado: a grade sai da tela do aparelho.</summary>
    Phone,
}

/// <summary>
/// Perfil de um dispositivo: as páginas e os widgets que aparecem nele, com a grade do tamanho da tela dele. Cada perfil
/// tem o seu layout e as suas instâncias; os plugins (e as contas deles) são os mesmos para todos.
/// </summary>
public sealed record DeviceProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = string.Empty;
    public DeviceKind Kind { get; init; }

    /// <summary>
    /// Qual aparelho: número de série da WigiDash, id da janela do monitor ou do celular pareado. null = o primeiro
    /// dispositivo deste tipo que não tem perfil próprio.
    /// </summary>
    public string? DeviceId { get; init; }

    /// <summary>Tamanho da tela em pixels. 0 = o da WigiDash. Ignorado na WigiDash.</summary>
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>Colunas e linhas da grade. 0 = as que cabem com células do tamanho das da WigiDash. Ignorado na WigiDash.</summary>
    public int Columns { get; init; }
    public int Rows { get; init; }

    /// <summary>Tamanho da tela do dispositivo.</summary>
    [JsonIgnore]
    public PixelSize Screen => Kind == DeviceKind.WigiDash || Width <= 0 || Height <= 0
        ? GridGeometry.WigiDash.Screen
        : new PixelSize(Width, Height);

    /// <summary>
    /// A grade do perfil. Colunas e linhas que não cabem na tela (perfil editado à mão) dão a grade que cabe, em vez de
    /// impedir o perfil de abrir.
    /// </summary>
    public GridGeometry CreateGrid()
    {
        if (Kind == DeviceKind.WigiDash)
            return GridGeometry.WigiDash;
        if (Columns > 0 && Rows > 0)
        {
            try
            {
                return new GridGeometry(Screen, Columns, Rows, gap: 4, marginX: 4, marginY: 4);
            }
            catch (ArgumentException)
            {
            }
        }
        return GridGeometry.Fit(Screen);
    }
}

/// <summary>
/// Os perfis, em <c>profiles.json</c> na pasta de dados. Sem o arquivo há um só: o da WigiDash, cujo layout e
/// instâncias continuam na própria pasta de dados (onde estavam antes de existir perfil). Os outros ficam em
/// <c>profiles/&lt;id&gt;/</c>.
/// </summary>
public sealed class ProfileStore(string dataDirectory)
{
    /// <summary>Id do perfil que já existia antes dos perfis: o da WigiDash, com os dados na raiz.</summary>
    public static readonly Guid DefaultId = new("6b1f4c2e-8d3a-4e57-9a10-0c5e2f7b3d41");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string DataDirectory { get; } = dataDirectory;
    public string Path => System.IO.Path.Combine(DataDirectory, "profiles.json");

    public static DeviceProfile Default { get; } = new() { Id = DefaultId, Name = "WigiDash", Kind = DeviceKind.WigiDash };

    /// <summary>Os perfis gravados; sem arquivo (ou ilegível), só o <see cref="Default"/>. Ids repetidos ficam no primeiro.</summary>
    public IReadOnlyList<DeviceProfile> Load()
    {
        if (!File.Exists(Path))
            return [Default];
        List<DeviceProfile>? profiles;
        try
        {
            profiles = JsonSerializer.Deserialize<List<DeviceProfile>>(File.ReadAllText(Path), Json);
        }
        catch (JsonException)
        {
            return [Default];
        }
        var loaded = (profiles ?? []).Where(p => p is not null).DistinctBy(p => p.Id).ToList();
        return loaded.Count == 0 ? [Default] : loaded;
    }

    /// <summary>Grava os perfis (escreve ao lado e troca).</summary>
    public void Save(IEnumerable<DeviceProfile> profiles)
    {
        Directory.CreateDirectory(DataDirectory);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profiles.ToList(), Json));
        File.Move(temp, Path, overwrite: true);
    }

    /// <summary>Pasta do layout e das instâncias do perfil.</summary>
    public string DataDirectoryOf(DeviceProfile profile) => profile.Id == DefaultId
        ? DataDirectory
        : System.IO.Path.Combine(DataDirectory, "profiles", profile.Id.ToString("N"));

    /// <summary>As opções do painel do perfil: as de <paramref name="template"/> com a pasta e a grade dele.</summary>
    public DashboardOptions OptionsFor(DeviceProfile profile, DashboardOptions template) =>
        template with { DataDirectory = DataDirectoryOf(profile), Grid = profile.CreateGrid() };

    /// <summary>
    /// O perfil de um dispositivo: o que tem o id dele; senão, o primeiro do mesmo tipo sem id, que ainda não foi
    /// dado a outro dispositivo (<paramref name="taken"/>). null = o dispositivo não tem perfil.
    /// </summary>
    public static DeviceProfile? Match(IEnumerable<DeviceProfile> profiles, DeviceKind kind, string? deviceId,
        IReadOnlySet<Guid>? taken = null)
    {
        var list = profiles.Where(p => p.Kind == kind).ToList();
        if (deviceId is not null && list.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) is { } own)
            return own;
        return list.FirstOrDefault(p => p.DeviceId is null && taken?.Contains(p.Id) != true);
    }
}
