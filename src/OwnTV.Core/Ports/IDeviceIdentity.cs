namespace OwnTV.Core.Ports;

/// <summary>Stable identity of this installation. Persisted by the infrastructure layer.</summary>
public interface IDeviceIdentity
{
    string DeviceId { get; }
    string Name { get; }
}
