using System;
using System.Collections.Generic;
using System.Linq;
using OpenWigi.Host.Profiles;

namespace OpenWigi.Manager.Services;

/// <summary>Um dispositivo que pode receber um perfil, como a página Perfis e Conexões mostram.</summary>
/// <param name="DeviceId">O id que o perfil guarda (ver <see cref="DeviceProfile.DeviceId"/>).</param>
/// <param name="Label">O nome do dispositivo.</param>
/// <param name="Target">A forma que o perfil ganha ao ser ligado a ele.</param>
public sealed record ProfileDevice(string DeviceId, string Label, ProfileTarget Target)
{
    public bool IsPrimary => DeviceId == ProfileStore.PrimaryDeviceId;
}

/// <summary>
/// A biblioteca de perfis, como o Stream Deck: um perfil (páginas e widgets) não é preso para sempre a um dispositivo.
/// Dá para trocar o perfil de um dispositivo, deixar perfis guardados, duplicar, exportar e importar. Quem abre os
/// painéis (App, AgentClient, NetworkDevices) escuta <see cref="Reassigned"/> e abre de novo o dispositivo que mudou.
/// </summary>
public sealed class ProfileLibrary(AgentClient agent, ManagerSettings settings, NetworkDevices network)
{
    private static ProfileStore Store => ManagerPaths.Profiles;

    /// <summary>A biblioteca mudou (perfil novo, renomeado, apagado, trocado).</summary>
    public event Action? Changed;

    /// <summary>O dispositivo (o id dele) ficou com outro perfil: o painel dele tem de abrir de novo.</summary>
    public event Action<string>? Reassigned;

    public IReadOnlyList<DeviceProfile> Profiles => Store.Load();

    /// <summary>
    /// Os dispositivos que este PC projeta e que podem ter perfil: a WigiDash principal, as outras do serviço, os
    /// dispositivos virtuais e os aparelhos na rede. Os espelhos e as telas de outros PCs não têm perfil.
    /// </summary>
    public IReadOnlyList<ProfileDevice> Devices
    {
        get
        {
            var list = new List<ProfileDevice>();
            var views = agent.DeviceViews;
            var primary = views.FirstOrDefault(v => !v.Local && v.Entry.Key.Length == 0);
            list.Add(new ProfileDevice(ProfileStore.PrimaryDeviceId, primary?.Name ?? "WigiDash (principal)",
                new ProfileTarget(ProfileStore.PrimaryDeviceId, DeviceKind.WigiDash)));
            foreach (var view in views.Where(v => !v.Local && v.Entry.Key.Length > 0 && v.Entry.HardwareId != Guid.Empty))
            {
                var id = view.Entry.HardwareId.ToString("D");
                list.Add(new ProfileDevice(id, view.Name, new ProfileTarget(id, DeviceKind.WigiDash)));
            }
            foreach (var window in settings.ScreenWindows.Where(w => w.Kind == ScreenWindowKind.Monitor))
            {
                // O tamanho certo vem quando a janela abre; até lá, o do lugar onde ela foi posta.
                var placed = window.Placement;
                list.Add(new ProfileDevice(window.MonitorKey, window.Name, new ProfileTarget(window.MonitorKey, DeviceKind.Monitor,
                    placed?.Width ?? 0, placed?.Height ?? 0, window.Columns, window.Rows)));
            }
            foreach (var pairing in network.Pairings)
            {
                var id = pairing.Id.ToString("D");
                list.Add(new ProfileDevice(id, pairing.Name, new ProfileTarget(id, DeviceKind.Phone, 0, 0, pairing.Columns, pairing.Rows)));
            }
            return list;
        }
    }

    /// <summary>O dispositivo onde o perfil está, ou null (solto na biblioteca, ou o dispositivo não existe mais).</summary>
    public ProfileDevice? DeviceOf(DeviceProfile profile, IReadOnlyList<ProfileDevice>? devices = null) =>
        profile.DeviceId is null ? null
        : (devices ?? Devices).FirstOrDefault(d => string.Equals(d.DeviceId, profile.DeviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>O perfil do dispositivo agora, ou null (ainda não abriu nenhuma vez).</summary>
    public DeviceProfile? ProfileOf(ProfileDevice device) => ProfileStore.Match(Store.Load(), device.DeviceId);

    /// <summary>Liga o perfil ao dispositivo e abre de novo os que mudaram (o dispositivo, e o de onde o perfil saiu).</summary>
    public void Assign(Guid profileId, ProfileDevice device)
    {
        var previous = Store.Assign(profileId, device.Target);
        Changed?.Invoke();
        Reassigned?.Invoke(device.DeviceId);
        if (previous is not null)
            Reassigned?.Invoke(previous);
    }

    /// <summary>Um perfil novo vazio ligado ao dispositivo (o que ele tinha fica guardado na biblioteca).</summary>
    public void AssignNew(ProfileDevice device, string name) => Assign(Store.Create(name).Id, device);

    public DeviceProfile Create(string name) => Notify(Store.Create(name));

    public DeviceProfile Duplicate(Guid profileId, string name) => Notify(Store.Duplicate(profileId, name));

    public void Rename(Guid profileId, string name)
    {
        Store.Rename(profileId, name);
        Changed?.Invoke();
    }

    /// <summary>Apaga um perfil que não está em nenhum dispositivo (quem chama confere com <see cref="DeviceOf"/>).</summary>
    public void Delete(Guid profileId)
    {
        Store.Delete(profileId);
        Changed?.Invoke();
    }

    public void Export(Guid profileId, string path) => Store.Export(profileId, path);

    public DeviceProfile Import(string path) => Notify(Store.Import(path));

    /// <summary>
    /// O dispositivo foi renomeado: o perfil dele acompanha se ainda tinha o nome antigo (o que ganhou ao ser criado).
    /// Perfil com nome próprio, dado na página Perfis, fica como está.
    /// </summary>
    public static void FollowDeviceRename(string deviceId, string oldName, string newName)
    {
        var store = Store;
        if (ProfileStore.Match(store.Load(), deviceId) is { } profile && string.Equals(profile.Name, oldName, StringComparison.Ordinal))
            store.Rename(profile.Id, newName);
    }

    /// <summary>
    /// O que acontece ao ligar <paramref name="profile"/> (null = um perfil novo vazio) a <paramref name="device"/>, para
    /// a pessoa confirmar.
    /// </summary>
    public string AssignWarning(DeviceProfile? profile, ProfileDevice device)
    {
        var devices = Devices;
        var current = ProfileOf(device);
        var parts = new List<string>();
        var restart = device.IsPrimary;
        if (profile is null)
            parts.Add($"O dispositivo \"{device.Label}\" passa a usar um perfil novo, sem widgets.");
        else
        {
            parts.Add($"O dispositivo \"{device.Label}\" passa a usar o perfil \"{profile.Name}\".");
            var target = device.Target;
            var reshaped = profile.Kind != target.Kind
                || (target.Kind != DeviceKind.WigiDash && (profile.Columns != target.Columns || profile.Rows != target.Rows));
            if (reshaped)
                parts.Add($"O perfil \"{profile.Name}\" ganha a grade do dispositivo \"{device.Label}\": widget que não couber sai da página (fica na cópia automática). " +
                    "Para manter o original como está, duplique-o antes na página Perfis.");
            if (DeviceOf(profile, devices) is { } elsewhere && elsewhere.DeviceId != device.DeviceId)
            {
                parts.Add($"O perfil sai do dispositivo \"{elsewhere.Label}\", que fica com um perfil novo vazio.");
                restart |= elsewhere.IsPrimary;
            }
        }
        if (current is not null)
            parts.Add($"O perfil que o dispositivo \"{device.Label}\" usa agora (\"{current.Name}\") fica guardado na biblioteca.");
        if (restart)
            parts.Add("O OpenWigiDash fecha e abre de novo para trocar o perfil da WigiDash principal.");
        return string.Join(" ", parts);
    }

    /// <summary>Texto curto da forma do perfil: tipo e grade.</summary>
    public static string FormOf(DeviceProfile profile)
    {
        var grid = profile.CreateGrid();
        return profile.Kind switch
        {
            DeviceKind.WigiDash => $"WigiDash · {grid.Columns} x {grid.Rows}",
            DeviceKind.Monitor => $"Janela {profile.Screen.Width} x {profile.Screen.Height} · {grid.Columns} x {grid.Rows}",
            _ => $"Navegador {profile.Screen.Width} x {profile.Screen.Height} · {grid.Columns} x {grid.Rows}",
        };
    }

    private DeviceProfile Notify(DeviceProfile profile)
    {
        Changed?.Invoke();
        return profile;
    }
}
