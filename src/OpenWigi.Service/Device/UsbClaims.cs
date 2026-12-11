namespace OpenWigi.Service.Device;

/// <summary>
/// Qual <see cref="DeviceHost"/> fica com qual WigiDash, quando há mais de uma no USB. Cada host guarda o caminho que
/// pegou até ele sumir da lista do Windows: a mesma WigiDash volta para o mesmo host depois de uma queda ou de um
/// reset, e outro host não abre (nem reseta) um aparelho que já tem dono.
/// </summary>
public sealed class UsbClaims
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, object> _owners = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// O caminho que <paramref name="owner"/> deve abrir entre os <paramref name="present"/>: o que já era dele, se ainda
    /// está lá, senão o primeiro sem dono. null = nenhum. Caminho que sumiu da lista perde o dono.
    /// </summary>
    public string? Claim(object owner, IReadOnlyList<string> present)
    {
        lock (_gate)
        {
            foreach (var gone in _owners.Keys.Where(k => !present.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
                _owners.Remove(gone);
            if (_owners.FirstOrDefault(o => ReferenceEquals(o.Value, owner)).Key is { } mine)
                return mine;
            var free = present.FirstOrDefault(p => !_owners.ContainsKey(p));
            if (free is not null)
                _owners[free] = owner;
            return free;
        }
    }

    /// <summary>Solta o caminho de <paramref name="owner"/> (o host foi desligado).</summary>
    public void Release(object owner)
    {
        lock (_gate)
            foreach (var key in _owners.Where(o => ReferenceEquals(o.Value, owner)).Select(o => o.Key).ToList())
                _owners.Remove(key);
    }

    /// <summary>Quantos caminhos têm dono.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _owners.Count;
        }
    }
}
