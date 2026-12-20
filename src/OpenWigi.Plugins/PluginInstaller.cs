using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace OpenWigi.Plugins;

/// <summary>
/// Plugin na pasta do usuário. <see cref="PackageId"/> é null quando foi copiado à mão (build local, deploy.ps1); aí
/// <see cref="Entry"/> (nome da DLL de entrada, sem .dll) e <see cref="LocalVersion"/> (versão da DLL) ajudam a reconhecer
/// de qual pacote da Loja ele é cópia.
/// </summary>
public sealed record InstalledPlugin(string Folder, string Directory, string? PackageId, PackageVersion? Version, bool PendingRemoval, bool PendingUpdate,
    string? Entry = null, PackageVersion? LocalVersion = null)
{
    /// <summary>Cópia à mão que pode ser o pacote <paramref name="packageId"/>: a pasta ou a DLL de entrada têm o id dele.</summary>
    public bool IsLocalCopyOf(string packageId) =>
        PackageId is null && (packageId.Equals(Folder, StringComparison.OrdinalIgnoreCase) || packageId.Equals(Entry, StringComparison.OrdinalIgnoreCase));

    /// <summary>É o pacote <paramref name="packageId"/>, instalado pela Loja ou como cópia à mão.</summary>
    public bool Is(string packageId) => packageId.Equals(PackageId, StringComparison.OrdinalIgnoreCase) || IsLocalCopyOf(packageId);

    /// <summary>Ids de pacote que esta cópia à mão pode ser (pasta e DLL de entrada). Vazio se veio da Loja.</summary>
    public IEnumerable<string> CandidatePackageIds => PackageId is not null
        ? []
        : new[] { Folder, Entry }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Cópia à mão de um plugin que está na Loja (<see cref="PackageId"/>), com a versão mais nova que serve. A Loja não
/// atualiza a cópia; "trocar" instala o pacote no lugar dela.
/// </summary>
public sealed record LocalCopy(InstalledPlugin Plugin, string PackageId, PackageVersion Latest)
{
    /// <summary>A Loja tem versão mais nova que a cópia (ou a cópia não diz a versão dela).</summary>
    public bool Outdated => Plugin.LocalVersion is not { } local || Latest > local;
}

/// <summary>Resultado da checagem: atualizações (inclusive de cópias à mão) e as cópias à mão reconhecidas na Loja.</summary>
public sealed record PluginCheck(IReadOnlyList<PluginUpdate> Updates, IReadOnlyList<LocalCopy> LocalCopies);

/// <summary>Resultado de instalar/atualizar: <see cref="Applied"/> é false quando a troca espera o manager reabrir.</summary>
public sealed record InstallResult(string Id, PackageVersion Version, PackageVersion? Previous, bool Applied);

/// <summary>
/// Versão mais nova e compatível no feed de um plugin instalado que está numa anterior. <see cref="LocalCopy"/>: o
/// instalado é uma cópia à mão do pacote <see cref="PackageId"/>; atualizar troca a cópia pela versão da Loja.
/// </summary>
public sealed record PluginUpdate(InstalledPlugin Plugin, PackageVersion Version, string PackageId, bool LocalCopy = false);

/// <summary>Falha esperada (pacote inexistente, incompatível, hash errado...), com mensagem para o usuário.</summary>
public sealed class PluginInstallException(string message) : Exception(message);

/// <summary>
/// Instala, atualiza e remove plugins do feed na pasta do usuário (<c>%LOCALAPPDATA%\OpenWigiDash\Widgets</c>).
/// Cada pacote vira <c>Widgets\&lt;id&gt;</c>; a troca passa pela pasta de espera (<see cref="PendingChanges"/>).
/// </summary>
public sealed class PluginInstaller(PluginFeed feed, string widgetsDirectory, string cacheDirectory)
{
    public static string DefaultWidgetsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenWigiDash", "Widgets");

    public static string DefaultCacheDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenWigiDash", "Cache", "packages");

    public string WidgetsDirectory => widgetsDirectory;

    /// <summary>Instala a versão pedida ou, sem ela, a mais nova compatível. Versão pedida pode estar fora da busca (unlisted).</summary>
    public async Task<InstallResult> InstallAsync(string id, string? version = null, CancellationToken cancellationToken = default)
    {
        var versions = await feed.GetVersionsAsync(id, cancellationToken);
        if (versions.Count == 0)
            throw new PluginInstallException($"Pacote {id} não encontrado no feed.");

        FeedVersion chosen;
        if (version is not null)
        {
            var wanted = PackageVersion.TryParse(version, out var parsed) ? parsed : throw new PluginInstallException($"Versão inválida: {version}");
            chosen = versions.FirstOrDefault(v => v.Version.Equals(wanted))
                ?? throw new PluginInstallException($"{id} não tem a versão {version}.");
            if (!chosen.IsCompatible)
                throw new PluginInstallException($"{id} {chosen.Version} {Requirement(chosen)}");
            if (feed.Policy.BlockReason(chosen.Id, chosen.Version) is { } reason)
                throw new PluginInstallException($"{id} {chosen.Version} está bloqueada: {reason}");
        }
        else
        {
            chosen = feed.PickInstallable(versions)
                ?? throw new PluginInstallException(PluginFeed.PickCompatible(versions) is not null
                    ? $"Todas as versões de {id} que servem para este OpenWigiDash estão bloqueadas."
                    : $"Nenhuma versão de {id} serve para este OpenWigiDash: a mais nova {Requirement(versions[^1])}");
        }

        var current = Find(chosen.Id);
        var applied = await InstallVersionAsync(chosen, cancellationToken);
        applied &= RemoveLocalCopy(current, chosen.Id);
        return new InstallResult(chosen.Id, chosen.Version, current?.Version ?? current?.LocalVersion, applied);
    }

    /// <summary>Atualiza um plugin instalado pelo feed. Null quando já está na mais nova compatível.</summary>
    public async Task<InstallResult?> UpdateAsync(string id, CancellationToken cancellationToken = default)
    {
        var installed = Find(id) ?? throw new PluginInstallException($"{id} não está instalado.");
        if (installed.PackageId is null)
            return await ReplaceLocalCopyAsync(installed, id, cancellationToken);
        if (installed.Version is null)
            throw new PluginInstallException($"{installed.Folder} não diz a versão instalada; instale de novo pela Loja.");
        var latest = feed.PickInstallable(await feed.GetVersionsAsync(installed.PackageId, cancellationToken));
        if (latest is null || !(latest.Version > installed.Version))
            return null;
        var applied = await InstallVersionAsync(latest, cancellationToken);
        return new InstallResult(latest.Id, latest.Version, installed.Version, applied);
    }

    /// <summary>
    /// Troca uma cópia à mão pela versão mais nova da Loja: o pacote entra na pasta dele e, se a cópia estava noutra pasta,
    /// ela sai (senão os dois carregariam). O id pedido é tentado primeiro; depois, a pasta e a DLL da cópia.
    /// </summary>
    private async Task<InstallResult> ReplaceLocalCopyAsync(InstalledPlugin copy, string id, CancellationToken cancellationToken)
    {
        foreach (var candidate in new[] { id }.Concat(copy.CandidatePackageIds).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var versions = await feed.GetVersionsAsync(candidate, cancellationToken);
            if (versions.Count == 0)
                continue;
            var latest = feed.PickInstallable(versions)
                ?? throw new PluginInstallException($"Nenhuma versão de {candidate} na Loja serve para este OpenWigiDash.");
            var applied = await InstallVersionAsync(latest, cancellationToken);
            applied &= RemoveLocalCopy(copy, latest.Id);
            return new InstallResult(latest.Id, latest.Version, copy.LocalVersion, applied);
        }
        throw new PluginInstallException($"{copy.Folder} foi copiado à mão e não está na Loja; não há como atualizar por aqui.");
    }

    // Cópia à mão do pacote numa pasta com outro nome: marca para sair. Na mesma pasta, o pacote já a substituiu.
    private bool RemoveLocalCopy(InstalledPlugin? copy, string packageId)
    {
        if (copy is not { PackageId: null } || copy.Folder.Equals(packageId, StringComparison.OrdinalIgnoreCase))
            return true;
        Directory.CreateDirectory(PendingChanges.PendingDirectory(widgetsDirectory));
        File.WriteAllText(PendingChanges.RemoveMarker(widgetsDirectory, copy.Folder), "");
        PendingChanges.Apply(widgetsDirectory);
        return !Directory.Exists(copy.Directory);
    }

    /// <summary>
    /// Plugins instalados pelo feed que têm versão compatível mais nova. Um pacote que falha (fora do feed,
    /// rede) fica de fora sem derrubar os outros; sem rede nenhuma, a exceção sobe.
    /// </summary>
    public async Task<IReadOnlyList<PluginUpdate>> CheckUpdatesAsync(CancellationToken cancellationToken = default) =>
        (await CheckAsync(cancellationToken)).Updates;

    /// <summary>
    /// Confere os instalados no feed: atualizações dos que vieram da Loja e cópias à mão de pacotes que estão na Loja
    /// (pela pasta ou pela DLL com o id do pacote, como faz o deploy.ps1). A cópia mais antiga que a Loja também entra
    /// nas atualizações. Um pacote que falha fica de fora sem derrubar os outros; sem rede nenhuma, a exceção sobe.
    /// </summary>
    public async Task<PluginCheck> CheckAsync(CancellationToken cancellationToken = default)
    {
        var updates = new List<PluginUpdate>();
        var copies = new List<LocalCopy>();
        HttpRequestException? failure = null;
        var checkedAny = false;
        var plugins = List().Where(p => !p.PendingRemoval).ToList();
        foreach (var plugin in plugins.Where(p => p is { PackageId: not null, Version: not null }))
        {
            try
            {
                var latest = feed.PickInstallable(await feed.GetVersionsAsync(plugin.PackageId!, cancellationToken));
                checkedAny = true;
                if (latest is not null && latest.Version > plugin.Version!)
                    updates.Add(new PluginUpdate(plugin, latest.Version, plugin.PackageId!));
            }
            catch (HttpRequestException ex)
            {
                failure = ex;
            }
        }
        // Cópia à mão do mesmo pacote que já veio da Loja (outra pasta): quem conta é a da Loja.
        foreach (var plugin in plugins.Where(p => p.PackageId is null && !p.PendingUpdate))
        {
            foreach (var candidate in plugin.CandidatePackageIds.Where(c => !plugins.Any(p => c.Equals(p.PackageId, StringComparison.OrdinalIgnoreCase))))
            {
                try
                {
                    var versions = await feed.GetVersionsAsync(candidate, cancellationToken);
                    checkedAny = true;
                    if (versions.Count == 0 || feed.PickInstallable(versions) is not { } latest)
                        continue;
                    var copy = new LocalCopy(plugin, latest.Id, latest.Version);
                    copies.Add(copy);
                    if (copy.Outdated)
                        updates.Add(new PluginUpdate(plugin, latest.Version, latest.Id, LocalCopy: true));
                    break;
                }
                catch (HttpRequestException ex)
                {
                    failure = ex;
                }
            }
        }
        if (!checkedAny && failure is not null)
            throw failure;
        return new PluginCheck(updates, copies);
    }

    /// <summary>Marca o plugin para sair e tenta tirar já. Dados e configurações das instâncias ficam.</summary>
    public bool Remove(string id)
    {
        var installed = Find(id) ?? throw new PluginInstallException($"{id} não está instalado.");
        Directory.CreateDirectory(PendingChanges.PendingDirectory(widgetsDirectory));
        var staged = PendingChanges.StagingDirectory(widgetsDirectory, installed.Folder);
        if (Directory.Exists(staged))
            Directory.Delete(staged, recursive: true);
        File.WriteAllText(PendingChanges.RemoveMarker(widgetsDirectory, installed.Folder), "");
        PendingChanges.Apply(widgetsDirectory);
        return !Directory.Exists(installed.Directory);
    }

    /// <summary>Plugins na pasta do usuário, com o que veio do feed e o que está pendente.</summary>
    public IReadOnlyList<InstalledPlugin> List()
    {
        if (!Directory.Exists(widgetsDirectory))
            return [];
        var pending = PendingChanges.List(widgetsDirectory);
        var folders = Directory.GetDirectories(widgetsDirectory)
            .Where(d => !Path.GetFileName(d).StartsWith('.'))
            .Select(d => Read(d, pending))
            .ToList();
        // Instalação nova ainda na espera: aparece com a versão que vai entrar.
        foreach (var (id, _) in pending.Where(p => !p.Remove && !folders.Any(f => f.Folder.Equals(p.Id, StringComparison.OrdinalIgnoreCase))))
        {
            var staged = Read(PendingChanges.StagingDirectory(widgetsDirectory, id), pending);
            folders.Add(staged with { Directory = Path.Combine(widgetsDirectory, id), PendingUpdate = true });
        }
        return folders.OrderBy(f => f.Folder, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Pelo id do pacote ou pela pasta; sem nenhum dos dois, a cópia à mão cuja DLL de entrada tem o id. O que veio da
    /// Loja ganha da cópia à mão.
    /// </summary>
    public InstalledPlugin? Find(string id)
    {
        var plugins = List();
        return plugins.FirstOrDefault(p => id.Equals(p.PackageId, StringComparison.OrdinalIgnoreCase))
            ?? plugins.FirstOrDefault(p => id.Equals(p.Folder, StringComparison.OrdinalIgnoreCase))
            ?? plugins.FirstOrDefault(p => p.IsLocalCopyOf(id));
    }

    private static InstalledPlugin Read(string directory, IReadOnlyList<(string Id, bool Remove)> pending)
    {
        var folder = Path.GetFileName(directory);
        string? packageId = null;
        PackageVersion? version = null;
        string? entry = null;
        var manifest = Path.Combine(directory, "plugin.json");
        if (File.Exists(manifest))
        {
            try
            {
                var json = JsonNode.Parse(File.ReadAllText(manifest));
                var package = json?["package"];
                packageId = (string?)package?["id"];
                PackageVersion.TryParse((string?)package?["version"], out version);
                entry = json?["entry"] is JsonValue value && value.TryGetValue<string>(out var name) && name.Length > 0 ? name : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
            }
        }
        entry ??= folder + ".dll";
        // Cópia à mão: a versão vem da DLL de entrada (a mesma <Version> do csproj que vira a versão do pacote).
        PackageVersion? localVersion = null;
        if (packageId is null)
            localVersion = DllVersion(Path.Combine(directory, entry));
        var removal = pending.Any(p => p.Remove && p.Id.Equals(folder, StringComparison.OrdinalIgnoreCase));
        var update = pending.Any(p => !p.Remove && p.Id.Equals(folder, StringComparison.OrdinalIgnoreCase));
        return new InstalledPlugin(folder, directory, packageId, version, removal, update,
            Path.GetFileNameWithoutExtension(entry), localVersion);
    }

    private static PackageVersion? DllVersion(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var info = FileVersionInfo.GetVersionInfo(path);
            return PackageVersion.TryParse(info.ProductVersion, out var product) ? product
                : PackageVersion.TryParse(info.FileVersion, out var file) ? file : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string Requirement(FeedVersion version) => version.SdkVersion is { } sdk
        ? $"requer OpenWigiDash com SDK {sdk.Major}.{sdk.Minor} (este é {OpenWigi.Sdk.OpenWigiSdk.Version.Major}.{OpenWigi.Sdk.OpenWigiSdk.Version.Minor})."
        : "não depende do SDK do OpenWigiDash, então não é um plugin.";

    private async Task<bool> InstallVersionAsync(FeedVersion version, CancellationToken cancellationToken)
    {
        var lower = version.Id.ToLowerInvariant();
        var file = Path.Combine(cacheDirectory, $"{lower}.{version.Version.Original.ToLowerInvariant()}.nupkg");
        var expected = await feed.GetPackageHashAsync(version, cancellationToken);
        if (!File.Exists(file) || (expected is not null && Hash(file) != expected))
            await feed.DownloadAsync(version, file, cancellationToken);
        if (expected is not null && Hash(file) != expected)
        {
            File.Delete(file);
            throw new PluginInstallException($"O hash de {version.Id} {version.Version} não confere com o do feed; nada foi instalado.");
        }

        var staging = PendingChanges.StagingDirectory(widgetsDirectory, version.Id);
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        var marker = PendingChanges.RemoveMarker(widgetsDirectory, version.Id);
        if (File.Exists(marker))
            File.Delete(marker);
        Directory.CreateDirectory(staging);
        try
        {
            Extract(file, staging, version);
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }

        PendingChanges.Apply(widgetsDirectory);
        return !Directory.Exists(staging);
    }

    private static string Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToBase64String(SHA512.HashData(stream));
    }

    // Extrai só plugin/, recusando caminho que saia da pasta (zip slip). Confere o packageType no .nuspec,
    // copia o ícone do pacote para icon.png (a loja usa offline) e marca a origem no plugin.json.
    internal static void Extract(string nupkg, string staging, FeedVersion version)
    {
        using var zip = ZipFile.OpenRead(nupkg);
        var nuspecEntry = zip.Entries.FirstOrDefault(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            ?? throw new PluginInstallException($"{version.Id} {version.Version} não tem .nuspec.");
        XDocument nuspec;
        using (var stream = nuspecEntry.Open())
            nuspec = XDocument.Load(stream);
        if (!nuspec.Descendants().Any(e => e.Name.LocalName == "packageType" && (string?)e.Attribute("name") == PluginFeed.PackageType))
            throw new PluginInstallException($"{version.Id} não é um plugin do OpenWigiDash (packageType {PluginFeed.PackageType} ausente).");

        var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        var extracted = 0;
        foreach (var entry in zip.Entries)
        {
            var name = Uri.UnescapeDataString(entry.FullName).Replace('\\', '/');
            if (!name.StartsWith("plugin/", StringComparison.OrdinalIgnoreCase) || name.EndsWith('/'))
                continue;
            var target = Path.GetFullPath(Path.Combine(root, name["plugin/".Length..]));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new PluginInstallException($"{version.Id} tem um arquivo fora da pasta do plugin ({entry.FullName}); nada foi instalado.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
            extracted++;
        }
        if (extracted == 0)
            throw new PluginInstallException($"{version.Id} {version.Version} não tem a pasta plugin/.");

        var icon = nuspec.Descendants().FirstOrDefault(e => e.Name.LocalName == "icon")?.Value.Trim().Replace('\\', '/');
        var iconTarget = Path.Combine(root, "icon.png");
        if (!string.IsNullOrEmpty(icon) && !File.Exists(iconTarget)
            && zip.Entries.FirstOrDefault(e => Uri.UnescapeDataString(e.FullName).Equals(icon, StringComparison.OrdinalIgnoreCase)) is { } iconEntry)
            iconEntry.ExtractToFile(iconTarget);

        var manifestPath = Path.Combine(root, "plugin.json");
        var manifest = File.Exists(manifestPath) ? JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject ?? [] : [];
        manifest["package"] = new JsonObject { ["id"] = version.Id, ["version"] = version.Version.Original };
        File.WriteAllText(manifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
