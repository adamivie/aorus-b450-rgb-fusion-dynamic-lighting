namespace AorusLampBridge.Core;

/// <summary>
/// Decides whether the controller may be driven, from three independent pieces of evidence:
/// the BIOS release, the LED IDs RGB Fusion logged (which controller the BIOS says is fitted) and the IT8295
/// firmware version read from the device. Fails closed on anything missing or unrecognised.
/// </summary>
public static class VariantGate
{
    public static GuardResult Evaluate(ProtocolVariant variant, LedIds? ids, uint? firmware, bool firmwareRequired)
    {
        var reasons = new List<string>();
        if (variant == ProtocolVariant.Unknown)
            reasons.Add("BIOS version is not a recognised Gigabyte release string.");

        if (ids is not null)
        {
            PathPrediction p = RgbFusionPath.PredictForB450(ids);
            if (p.Path != ControlPath.It8295Smbus)
                reasons.Add($"RGB Fusion's LED IDs select {p.Path}, not the IT8295: {p.Reason}");
        }
        else if (variant == ProtocolVariant.F60Plus)
        {
            reasons.Add("On F60+ the LED IDs RGB Fusion logged are required to confirm the IT8295 path; none were found " +
                        "(start RGB Fusion once so it logs them, then close it).");
        }

        if (firmware is null)
        {
            if (firmwareRequired) reasons.Add("IT8295 firmware version has not been read.");
        }
        else if (!Fusion2Protocol.IsKnownFirmware(firmware.Value))
        {
            reasons.Add($"IT8295 firmware version 0x{firmware.Value:X8} is not a class RGB Fusion recognises.");
        }

        return reasons.Count == 0 ? GuardResult.Ok() : new GuardResult(false, reasons);
    }
}
