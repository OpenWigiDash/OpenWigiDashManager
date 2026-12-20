using System.Text.Json;
using System.Text.Json.Serialization;
using OpenWigi.Host.Layout;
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

    // Última leitura de cada profiles.json (o manager lê a lista a cada desenho da tela): só relê quando o arquivo muda.
    private static readonly Dictionary<string, (DateTime Written, long Length, IReadOnlyList<DeviceProfile> Profiles)> Cache = [];

    /// <summary>Os perfis gravados; sem arquivo (ou ilegível), só o <see cref="Default"/>. Ids repetidos ficam no primeiro.</summary>
    public IReadOnlyList<DeviceProfile> Load()
    {
        var file = new FileInfo(Path);
        if (!file.Exists)
            return [Default];
        lock (Cache)
            if (Cache.TryGetValue(Path, out var cached) && cached.Written == file.LastWriteTimeUtc && cached.Length == file.Length)
                return cached.Profiles;
        List<DeviceProfile>? profiles;
        try
        {
            profiles = JsonSerializer.Deserialize<List<DeviceProfile>>(ReadShared(Path), Json);
        }
        catch (JsonException)
        {
            return [Default];
        }
        var loaded = (profiles ?? []).Where(p => p is not null).DistinctBy(p => p.Id).ToList();
        IReadOnlyList<DeviceProfile> result = loaded.Count == 0 ? [Default] : loaded;
        lock (Cache)
            Cache[Path] = (file.LastWriteTimeUtc, file.Length, result);
        return result;
    }

    /// <summary>Grava os perfis (escreve ao lado e troca).</summary>
    public void Save(IEnumerable<DeviceProfile> profiles)
    {
        Directory.CreateDirectory(DataDirectory);
        var temp = Path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profiles.ToList(), Json));
        // Outra parte do manager pode estar lendo o arquivo nesse instante: a troca espera um pouco e tenta de novo.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, Path, overwrite: true);
                break;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 10)
            {
                Thread.Sleep(20 * attempt);
            }
        }
        lock (Cache)
            Cache.Remove(Path);
    }

    // Lê deixando outro processo ou thread trocar o arquivo ao mesmo tempo (FileShare.Delete), com novas tentativas.
    private static string ReadShared(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (IOException) when (attempt < 10 && File.Exists(path))
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }

    /// <summary>Pasta do layout e das instâncias do perfil.</summary>
    public string DataDirectoryOf(DeviceProfile profile) => profile.Id == DefaultId
        ? DataDirectory
        : System.IO.Path.Combine(DataDirectory, "profiles", profile.Id.ToString("N"));

    /// <summary>As opções do painel do perfil: as de <paramref name="template"/> com a pasta e a grade dele.</summary>
    public DashboardOptions OptionsFor(DeviceProfile profile, DashboardOptions template) =>
        template with { DataDirectory = DataDirectoryOf(profile), Grid = profile.CreateGrid() };

    /// <summary>
    /// O perfil de um dispositivo: o que está ligado ao id dele, de qualquer tipo (o tipo acompanha o dispositivo ao
    /// ligar, ver <see cref="Assign"/>). null = o dispositivo ainda não tem perfil. Perfil solto (sem id) fica na
    /// biblioteca: não é pego sozinho por dispositivo novo.
    /// </summary>
    public static DeviceProfile? Match(IEnumerable<DeviceProfile> profiles, string? deviceId) =>
        deviceId is null ? null : profiles.FirstOrDefault(p => string.Equals(p.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Id da WigiDash principal (a do serviço com chave vazia, ou o emulador principal).</summary>
    public const string PrimaryDeviceId = "principal";

    private static readonly Lock Gate = new();

    /// <summary>
    /// O perfil da WigiDash principal: o ligado a <see cref="PrimaryDeviceId"/>. Sem nenhum, o <see cref="Default"/> (o
    /// de antes dos perfis), se estiver solto; se ele foi para outro dispositivo, um perfil novo vazio. Fica gravado.
    /// </summary>
    public DeviceProfile ResolvePrimary()
    {
        lock (Gate)
        {
            var profiles = Load().ToList();
            if (Match(profiles, PrimaryDeviceId) is { } own)
                return own;
            var index = profiles.FindIndex(p => p.Id == DefaultId);
            DeviceProfile primary;
            if (index >= 0 && profiles[index].DeviceId is null)
            {
                primary = profiles[index] with { DeviceId = PrimaryDeviceId, Kind = DeviceKind.WigiDash };
                profiles[index] = primary;
            }
            else if (index < 0)
            {
                primary = Default with { DeviceId = PrimaryDeviceId };
                profiles.Insert(0, primary);
            }
            else
            {
                primary = new DeviceProfile { Name = UniqueName(profiles, "WigiDash"), Kind = DeviceKind.WigiDash, DeviceId = PrimaryDeviceId };
                profiles.Add(primary);
            }
            Save(profiles);
            return primary;
        }
    }

    /// <summary>
    /// O perfil do dispositivo <paramref name="deviceId"/>; sem nenhum, cria um vazio com <paramref name="create"/> (nome
    /// livre na biblioteca) e grava. <paramref name="update"/> ajusta o perfil ao dispositivo (tamanho, grade) e grava se mudou.
    /// </summary>
    public DeviceProfile Resolve(string deviceId, Func<IReadOnlyList<DeviceProfile>, DeviceProfile> create,
        Func<DeviceProfile, DeviceProfile>? update = null)
    {
        lock (Gate)
        {
            var profiles = Load().ToList();
            if (Match(profiles, deviceId) is not { } profile)
            {
                profile = create(profiles) with { DeviceId = deviceId };
                profile = profile with { Name = UniqueName(profiles, profile.Name) };
                profiles.Add(profile);
                Save(profiles);
            }
            if (update is not null && update(profile) is var updated && updated != profile)
            {
                profiles[profiles.FindIndex(p => p.Id == profile.Id)] = updated;
                Save(profiles);
                profile = updated;
            }
            return profile;
        }
    }

    /// <summary>
    /// Liga o perfil <paramref name="profileId"/> ao dispositivo <paramref name="target"/>: o perfil que estava nele
    /// fica solto na biblioteca, e o perfil (se estava em outro dispositivo) sai de lá; esse outro ganha um perfil
    /// vazio quando abrir de novo. O perfil passa a ter o tipo, a tela e a grade do dispositivo: o layout é encaixado
    /// na grade nova ao abrir, e o que não couber sai (a cópia automática de antes de abrir guarda tudo).
    /// Devolve o dispositivo de onde o perfil saiu, ou null.
    /// </summary>
    public string? Assign(Guid profileId, ProfileTarget target)
    {
        lock (Gate)
        {
            var profiles = Load().ToList();
            var index = profiles.FindIndex(p => p.Id == profileId);
            if (index < 0)
                throw new InvalidOperationException("O perfil não existe mais.");
            var previous = profiles[index].DeviceId;
            for (var i = 0; i < profiles.Count; i++)
                if (i != index && string.Equals(profiles[i].DeviceId, target.DeviceId, StringComparison.OrdinalIgnoreCase))
                    profiles[i] = profiles[i] with { DeviceId = null };
            profiles[index] = profiles[index] with
            {
                DeviceId = target.DeviceId,
                Kind = target.Kind,
                Width = target.Kind == DeviceKind.WigiDash ? 0 : target.Width,
                Height = target.Kind == DeviceKind.WigiDash ? 0 : target.Height,
                Columns = target.Kind == DeviceKind.WigiDash ? 0 : target.Columns,
                Rows = target.Kind == DeviceKind.WigiDash ? 0 : target.Rows,
            };
            Save(profiles);
            return string.Equals(previous, target.DeviceId, StringComparison.OrdinalIgnoreCase) ? null : previous;
        }
    }

    /// <summary>Perfil novo vazio, solto na biblioteca (com a forma da WigiDash até ser ligado a um dispositivo).</summary>
    public DeviceProfile Create(string name)
    {
        lock (Gate)
        {
            var profiles = Load().ToList();
            var profile = new DeviceProfile { Name = UniqueName(profiles, name), Kind = DeviceKind.WigiDash };
            profiles.Add(profile);
            Save(profiles);
            return profile;
        }
    }

    /// <summary>Cópia do perfil (páginas, widgets e as configurações deles), solta na biblioteca, com a mesma forma.</summary>
    public DeviceProfile Duplicate(Guid profileId, string name)
    {
        lock (Gate)
        {
            var profiles = Load().ToList();
            var source = profiles.FirstOrDefault(p => p.Id == profileId) ?? throw new InvalidOperationException("O perfil não existe mais.");
            var copy = source with { Id = Guid.NewGuid(), Name = UniqueName(profiles, name), DeviceId = null };
            CopyData(DataDirectoryOf(source), DataDirectoryOf(copy));
            profiles.Add(copy);
            Save(profiles);
            return copy;
        }
    }

    /// <summary>Muda o nome do perfil (o nome do dispositivo não muda).</summary>
    public void Rename(Guid profileId, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return;
        lock (Gate)
        {
            var profiles = Load().ToList();
            var index = profiles.FindIndex(p => p.Id == profileId);
            if (index < 0)
                return;
            profiles[index] = profiles[index] with { Name = name };
            Save(profiles);
        }
    }

    /// <summary>
    /// Apaga o perfil e os dados dele. O <see cref="Default"/> não sai (os dados dele são a raiz da pasta). Quem chama
    /// garante que o perfil não está aberto num dispositivo.
    /// </summary>
    public void Delete(Guid profileId)
    {
        if (profileId == DefaultId)
            throw new InvalidOperationException("O perfil original não pode ser apagado.");
        lock (Gate)
        {
            var profiles = Load().ToList();
            var profile = profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is null)
                return;
            profiles.Remove(profile);
            Save(profiles);
            var folder = DataDirectoryOf(profile);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Nome do arquivo com o perfil (nome, tipo, tela e grade) dentro do .zip exportado.</summary>
    public const string ProfileEntry = "profile.json";

    /// <summary>
    /// Grava o perfil num .zip: o mesmo formato da cópia do layout (dá para restaurar em Ajustes), com o
    /// <see cref="ProfileEntry"/> a mais para importar como perfil.
    /// </summary>
    public void Export(Guid profileId, string destination)
    {
        var profile = Load().FirstOrDefault(p => p.Id == profileId) ?? throw new InvalidOperationException("O perfil não existe mais.");
        var folder = DataDirectoryOf(profile);
        var layoutPath = System.IO.Path.Combine(folder, "layout.json");
        var text = File.Exists(layoutPath) ? File.ReadAllText(layoutPath) : LayoutStore.Serialize(new DashboardLayout());
        LayoutArchive.Export(destination, text, LayoutStore.InstanceIdsOf(text), System.IO.Path.Combine(folder, "instances"));
        LayoutArchive.AddEntryText(destination, ProfileEntry, JsonSerializer.Serialize(profile with { DeviceId = null }, Json));
    }

    /// <summary>
    /// Traz um .zip como perfil novo, solto na biblioteca. Vale o exportado aqui e também a cópia de layout (sem
    /// <see cref="ProfileEntry"/>: vira um perfil da WigiDash com o nome do arquivo). Arquivo inválido dá
    /// <see cref="InvalidDataException"/> e nada muda.
    /// </summary>
    public DeviceProfile Import(string path)
    {
        var text = LayoutArchive.ReadLayoutText(path);
        DeviceProfile? described = null;
        if (LayoutArchive.ReadEntryText(path, ProfileEntry) is { } json)
        {
            try
            {
                described = JsonSerializer.Deserialize<DeviceProfile>(json, Json);
            }
            catch (JsonException)
            {
            }
        }
        var name = described?.Name is { Length: > 0 } n ? n : System.IO.Path.GetFileNameWithoutExtension(path);
        var form = described ?? new DeviceProfile { Kind = DeviceKind.WigiDash };
        // Lê antes de gravar qualquer coisa: layout ruim não deixa perfil pela metade.
        LayoutStore.Parse(text, form.CreateGrid());

        lock (Gate)
        {
            var profiles = Load().ToList();
            var profile = form with { Id = Guid.NewGuid(), Name = UniqueName(profiles, name), DeviceId = null };
            var folder = DataDirectoryOf(profile);
            Directory.CreateDirectory(folder);
            File.WriteAllText(System.IO.Path.Combine(folder, "layout.json"), text);
            LayoutArchive.ExtractInstances(path, System.IO.Path.Combine(folder, "instances"), LayoutStore.InstanceIdsOf(text));
            profiles.Add(profile);
            Save(profiles);
            return profile;
        }
    }

    /// <summary><paramref name="name"/>, ou com " (2)", " (3)"... se já houver um perfil com esse nome.</summary>
    public static string UniqueName(IEnumerable<DeviceProfile> profiles, string name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "Perfil" : name.Trim();
        var names = profiles.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains(name))
            return name;
        for (var i = 2; ; i++)
            if (!names.Contains($"{name} ({i})"))
                return $"{name} ({i})";
    }

    // Os dados de um perfil: layout, widgets conhecidos e as instâncias. Do Default (a raiz) não leva o resto da pasta.
    private static void CopyData(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in new[] { "layout.json", "known-widgets.json" })
        {
            var source = System.IO.Path.Combine(from, file);
            if (File.Exists(source))
                File.Copy(source, System.IO.Path.Combine(to, file), overwrite: true);
        }
        var instances = System.IO.Path.Combine(from, "instances");
        if (!Directory.Exists(instances))
            return;
        foreach (var file in Directory.GetFiles(instances, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            var target = System.IO.Path.Combine(to, "instances", System.IO.Path.GetRelativePath(instances, file));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}

/// <summary>Dispositivo que recebe um perfil: o id dele e a forma que o perfil ganha (tipo, tela, grade).</summary>
public sealed record ProfileTarget(string DeviceId, DeviceKind Kind, int Width = 0, int Height = 0, int Columns = 0, int Rows = 0);
