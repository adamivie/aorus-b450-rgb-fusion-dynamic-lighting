namespace AorusLampBridge.Core;

/// <summary>24-bit colour.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Black => default;

    public static Rgb Parse(string hex)
    {
        string s = hex.StartsWith('#') ? hex[1..] : hex;
        if (s.Length != 6 || !uint.TryParse(s, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out uint v))
            throw new FormatException($"Colour must be six hex digits (RRGGBB), got \"{hex}\".");
        return new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public override string ToString() => $"{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// Clean-room encoder for the pre-F60 RGB Fusion 2 SMBus (ITE IT8295) protocol.
///
/// Protocol facts (behaviour, not code, taken from OpenRGB's GPL-2.0 controller as a reference):
///  * 7-bit SMBus address 0x68 on the FCH's primary SMBus port.
///  * Ten "division" slots of 16 bytes. Each division is one lighting zone and holds exactly ONE colour.
///    There is no per-LED colour data and no LED-count register: the digital (ARGB) header is driven by
///    the MCU firmware as a single zone, so per-LED ARGB control is not possible with this controller.
///  * Slots are written two at a time with an SMBus Block Write of 32 bytes to command 0x20 + 2*(division/2).
///    The device state cannot be read back, so writing one division necessarily rewrites its pair partner.
///  * Changes take effect after an SMBus Write Word of 0x01FF to command 0x17.
///
/// Slot layout (byte offsets):
///   0 unused (0)   1 mode   2 max brightness   3 min brightness   4 blue   5 green   6 red   7 white
///   8..13 timers 1-3 (LSB, MSB, milliseconds)   14..15 mode options
/// </summary>
public static class Fusion2Protocol
{
    public const byte SmbusAddress = 0x68;
    public const int DivisionCount = 10;
    public const int SlotSize = 16;
    public const int PairSize = 2 * SlotSize; // 32 = SMBus block maximum
    public const byte LedStartCommand = 0x20;
    public const byte ApplyCommand = 0x17;
    public const ushort ApplyValue = 0x01FF;

    /// <summary>Block Read, 4 bytes, big-endian firmware version (RGB Fusion reads this at every start).</summary>
    public const byte FirmwareCommand = 0x30;

    public const byte ModeStatic = 0x04;
    public const byte BrightnessMax = 0x64;

    private const int IdxMode = 1, IdxMaxBrightness = 2, IdxBlue = 4, IdxGreen = 5, IdxRed = 6;

    /// <summary>Block-write command byte for the slot pair containing <paramref name="division"/>.</summary>
    public static byte PairCommand(int division)
    {
        ValidateDivision(division);
        return (byte)(LedStartCommand + 2 * (division / 2));
    }

    public static int PartnerOf(int division)
    {
        ValidateDivision(division);
        return division ^ 1;
    }

    /// <summary>The only block-write commands this adapter may ever issue: 0x20, 0x22, 0x24, 0x26, 0x28.</summary>
    public static bool IsPairCommand(byte command) =>
        command >= LedStartCommand && command <= LedStartCommand + 2 * (DivisionCount / 2 - 1) &&
        (command - LedStartCommand) % 2 == 0;

    public static void EncodeStaticSlot(Span<byte> slot, Rgb color, byte brightness = BrightnessMax)
    {
        if (slot.Length != SlotSize) throw new ArgumentException("Slot must be 16 bytes.", nameof(slot));
        if (brightness > BrightnessMax) throw new ArgumentOutOfRangeException(nameof(brightness));
        slot.Clear();
        slot[IdxMode] = ModeStatic;
        slot[IdxMaxBrightness] = brightness;
        slot[IdxBlue] = color.B;
        slot[IdxGreen] = color.G;
        slot[IdxRed] = color.R;
    }

    /// <summary>
    /// Builds the 32-byte payload for the pair containing <paramref name="division"/>: that division static
    /// <paramref name="color"/>, its partner static <paramref name="partnerColor"/>.
    /// </summary>
    public static (byte Command, byte[] Payload) BuildStaticPair(int division, Rgb color, Rgb partnerColor)
    {
        byte command = PairCommand(division);
        byte[] payload = new byte[PairSize];
        int even = division & ~1;
        Rgb evenColor = division == even ? color : partnerColor;
        Rgb oddColor = division == even ? partnerColor : color;
        EncodeStaticSlot(payload.AsSpan(0, SlotSize), evenColor);
        EncodeStaticSlot(payload.AsSpan(SlotSize, SlotSize), oddColor);
        return (command, payload);
    }

    public static uint ParseFirmware(ReadOnlySpan<byte> block)
    {
        if (block.Length != 4) throw new InvalidDataException($"Firmware version block must be 4 bytes, got {block.Length}.");
        return (uint)block[0] << 24 | (uint)block[1] << 16 | (uint)block[2] << 8 | block[3];
    }

    /// <summary>Firmware classes RGB Fusion 26.09.23.1 recognises: 0x0001xxxx, 0x0002xxxx, 0x0003xxxx.</summary>
    public static bool IsKnownFirmware(uint version) => version is >= 0x0001_0000 and < 0x0004_0000;

    public static string DescribeFirmware(uint version) => version switch
    {
        >= 0x0001_0000 and < 0x0002_0000 => "class v1",
        0x0002_0100 or 0x0002_0201 => "class v2 (array control)",
        0x0002_0500 => "class v2 (0x00020500)",
        >= 0x0002_0000 and < 0x0003_0000 => "class v2",
        >= 0x0003_0000 and < 0x0004_0000 => "class v3 (all-wave)",
        _ => "unrecognised",
    };

    public static void ValidateDivision(int division)
    {
        if ((uint)division >= DivisionCount)
            throw new ArgumentOutOfRangeException(nameof(division), division, "Division must be 0-9.");
    }
}

/// <summary>
/// The adapter's entire hardware surface. Implementations must target address 0x68 only and must reject
/// anything other than a 32-byte block write to a pair command, the 0x01FF apply word, or the 0x30 firmware read.
/// </summary>
public interface IFusion2Bus
{
    IDisposable Acquire();
    /// <summary>The only read: Block Read of command 0x30 (4-byte firmware version). Caller holds the lease.</summary>
    uint ReadFirmwareVersion();
    void WritePair(byte command, ReadOnlySpan<byte> payload32);
    void Apply();
}

public static class Fusion2Writer
{
    /// <summary>Writes one division static, partner static <paramref name="partnerColor"/>, then applies.</summary>
    public static void WriteStatic(IFusion2Bus bus, int division, Rgb color, Rgb partnerColor)
    {
        (byte command, byte[] payload) = Fusion2Protocol.BuildStaticPair(division, color, partnerColor);
        using (bus.Acquire())
        {
            bus.WritePair(command, payload);
            bus.Apply();
        }
    }
}
