using System.ComponentModel.DataAnnotations;

namespace SmartEnergyApi.Models;

/// <summary>
/// A real ESP32 plug that switched on, joined Wi-Fi and announced itself to the server but is not yet added by a user.
/// The app's "Add device" scan lists the ones seen in the last seconds; adding one claims it and hands it its key.
/// </summary>
public class PendingDevice
{
    public int Id { get; set; }

    /// <summary>Unique id of the ESP32 chip (from its MAC address), 12 hex characters.</summary>
    [Required, MaxLength(20)]
    public string ChipId { get; set; } = "";

    /// <summary>Random secret the ESP32 created for itself: only the plug that knows it can receive the device key.</summary>
    [Required, MaxLength(64)]
    public string Secret { get; set; } = "";

    public int Rssi { get; set; }
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    public int? ClaimedDeviceId { get; set; }
    public DateTime? ClaimedAt { get; set; }
}
