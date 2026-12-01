namespace AorusLampBridge.Core;

/// <summary>
/// Turns LampArray frames into the minimum set of Fusion 2 writes. Keeps the full ten-division state:
/// lamp divisions take the host colour, every other division is held static black (off). Only slot pairs whose
/// bytes changed since the last successful write are emitted, followed by one apply.
/// </summary>
public sealed class FrameComposer
{
    private readonly LampArrayLayout layout;
    private readonly Rgb[] divisions = new Rgb[Fusion2Protocol.DivisionCount];
    private readonly byte[]?[] lastWritten = new byte[]?[Fusion2Protocol.DivisionCount / 2];

    public FrameComposer(LampArrayLayout layout)
    {
        layout.Validate();
        this.layout = layout;
    }

    public void SetLampColors(IReadOnlyList<LampColor> colors)
    {
        if (colors.Count != layout.Lamps.Count) throw new ArgumentException("Frame lamp count mismatch.");
        for (int i = 0; i < colors.Count; i++) divisions[layout.Lamps[i].Division] = colors[i].ToRgb();
    }

    /// <summary>Sets every lamp to one colour (used for the configured release behaviour).</summary>
    public void SetAll(Rgb color)
    {
        foreach (Lamp l in layout.Lamps) divisions[l.Division] = color;
    }

    /// <summary>Pairs (command, payload) that differ from what the controller last acknowledged.</summary>
    public IReadOnlyList<(int Pair, byte Command, byte[] Payload)> PendingWrites()
    {
        var writes = new List<(int, byte, byte[])>();
        for (int pair = 0; pair < Fusion2Protocol.DivisionCount / 2; pair++)
        {
            int even = pair * 2;
            // Pairs with no lamp are never touched: the controller keeps whatever it already shows there.
            if (!layout.Lamps.Any(l => l.Division == even || l.Division == even + 1)) continue;
            (byte command, byte[] payload) = Fusion2Protocol.BuildStaticPair(even, divisions[even], divisions[even + 1]);
            if (lastWritten[pair] is null || !lastWritten[pair]!.AsSpan().SequenceEqual(payload))
                writes.Add((pair, command, payload));
        }
        return writes;
    }

    public void MarkWritten(int pair, byte[] payload) => lastWritten[pair] = payload;

    /// <summary>Forget acknowledged state (after a bus error or a competitor), forcing a full rewrite next time.</summary>
    public void Invalidate() => Array.Clear(lastWritten);

    /// <summary>Writes pending pairs then applies once. Returns the number of pairs written.</summary>
    public int Flush(IFusion2Bus bus)
    {
        var writes = PendingWrites();
        if (writes.Count == 0) return 0;
        using (bus.Acquire())
        {
            foreach (var w in writes) bus.WritePair(w.Command, w.Payload);
            bus.Apply();
        }
        // Only record state the controller acknowledged in full (pair writes and the apply).
        foreach (var w in writes) MarkWritten(w.Pair, w.Payload);
        return writes.Count;
    }
}
