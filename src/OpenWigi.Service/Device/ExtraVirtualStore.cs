using OpenWigi.Ipc;

namespace OpenWigi.Service.Device;

/// <summary>
/// Quantas WigiDash virtuais a mais o serviço mantém, além do aparelho principal (para testar vários dispositivos
/// sem os aparelhos). É da máquina, como o <see cref="DeviceChoiceStore"/>.
/// </summary>
public sealed class ExtraVirtualStore(string path, ILogger<ExtraVirtualStore> logger)
{
    /// <summary>%ProgramData%\OpenWigiDash\Service\virtual-devices.txt: uma linha com o número.</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenWigiDash", "Service", "virtual-devices.txt");

    public int Load()
    {
        try
        {
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out var count))
                return Math.Clamp(count, 0, SetExtraVirtualDevices.Max);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Não deu para ler as WigiDash virtuais a mais em {Path}: {Message}", path, ex.Message);
        }
        return 0;
    }

    public void Save(int count)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Math.Clamp(count, 0, SetExtraVirtualDevices.Max).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Não deu para gravar as WigiDash virtuais a mais em {Path}: {Message}", path, ex.Message);
        }
    }
}
