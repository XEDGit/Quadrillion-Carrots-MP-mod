namespace Qcmp;

/// <summary>
/// Each player's colour, picked from their player id (the host is 0, clients 1..16), so every game shows the same
/// player in the same colour without sending anything: shirt and cap, name above the head, name in the chat.
/// </summary>
internal static class PlayerColors
{
    public static readonly Unity.Color[] Palette =
    [
        new(1f, 0.55f, 0.1f),   // orange (the host)
        new(0.25f, 0.55f, 1f),  // blue
        new(0.3f, 0.85f, 0.35f),// green
        new(0.95f, 0.3f, 0.3f), // red
        new(0.8f, 0.4f, 0.95f), // purple
        new(1f, 0.85f, 0.2f),   // yellow
        new(0.2f, 0.9f, 0.9f),  // cyan
        new(1f, 0.45f, 0.75f),  // pink
    ];

    public static int Index(byte id) => id % Palette.Length;

    public static Unity.Color For(byte id) => Palette[Index(id)];

    /// <summary>The colour as a TextMeshPro tag value (#RRGGBB), lightened a little so it reads on a dark backdrop.</summary>
    public static string Hex(byte id)
    {
        var c = For(id);
        static int Ch(float v) => (int)Math.Clamp((v + (1 - v) * 0.25f) * 255f, 0, 255);
        return $"#{Ch(c.R):X2}{Ch(c.G):X2}{Ch(c.B):X2}";
    }
}
