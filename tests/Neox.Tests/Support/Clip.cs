using Neox.Server.Streaming;

namespace Neox.Tests.Support;

/// <summary>
/// The still clip that the server carries inside itself: 6.4 seconds of H.264 video (160 pictures)
/// and AAC sound, as real chunk files. Tests use it wherever they need real chunks.
/// </summary>
public static class Clip
{
    public static byte[] VideoInit => Read("video-init.mp4");
    public static byte[] Video => Read("video.m4s");
    public static byte[] SoundInit => Read("sound-init.mp4");
    public static byte[] Sound => Read("sound.m4s");

    private static byte[] Read(string name)
    {
        using var stream = typeof(Filler).Assembly.GetManifestResourceStream($"Filler.{name}")
            ?? throw new InvalidOperationException($"The server was built without {name}.");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }
}
