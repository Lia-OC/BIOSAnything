using BiosStudio.Codecs.Legacy;
using BiosStudio.Codecs.Lzma;
using BiosStudio.Codecs.Modern;
using BiosStudio.Codecs.Tiano;
using BiosStudio.Codecs.Zlib;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.Codecs;

/// <summary>
/// Entry point for registering all UEFI and Legacy firmware compression codecs into a <see cref="CodecRegistry"/>.
/// </summary>
public static class CodecsBootstrap
{
    public static void RegisterAll(CodecRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        registry.Register(new NoneCodec());
        registry.Register(new LzmaCodec());
        registry.Register(new Lzma86Codec());
        registry.Register(new TianoCodec());
        registry.Register(new Efi11Codec());
        registry.Register(new ZlibCodec());
        registry.Register(new AmdZlibCodec());
        registry.Register(new GzipCodec());
        registry.Register(new BrotliCodec());
        registry.Register(new Lh5Codec());
        registry.Register(new Lh0Codec());
        registry.Register(new PhoenixLzintCodec());
        registry.Register(new PhoenixLzssCodec());
    }

    /// <summary>
    /// Creates a new <see cref="CodecRegistry"/> pre-populated with all built-in UEFI and Legacy codecs.
    /// </summary>
    public static CodecRegistry CreateDefaultRegistry()
    {
        var registry = new CodecRegistry();
        RegisterAll(registry);
        return registry;
    }
}
