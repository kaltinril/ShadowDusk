#nullable enable

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Shouldly;
using Xunit;

namespace ShadowDusk.Core.Tests;

public sealed class ElfImagesTests
{
    private const string BuildId = "0123456789abcdef";

    [Theory]
    [InlineData(0UL)]
    [InlineData(0x400000UL)]
    public void MappedBuildId_FirstSegmentAtAnyVirtualAddress_ReadsTheNote(ulong firstAddress) =>
        Read(Image(firstAddress, programHeadersAt: 64)).ShouldBe(BuildId);

    [Fact]
    public void MappedBuildId_ProgramHeadersBeyondTheHeaderPage_AreNotRead() =>
        Read(Image(firstAddress: 0, programHeadersAt: 4096)).ShouldBeNull();

    [Fact]
    public void MappedBuildId_NoElfMagicAtTheBase_IsNull()
    {
        byte[] image = Image(firstAddress: 0, programHeadersAt: 64);
        image[1] = (byte)'X';
        Read(image).ShouldBeNull();
    }

    private static string? Read(byte[] image)
    {
        GCHandle pin = GCHandle.Alloc(image, GCHandleType.Pinned);
        try
        {
            return ElfImages.MappedBuildId(pin.AddrOfPinnedObject());
        }
        finally
        {
            pin.Free();
        }
    }

    /// <summary>A one-page-header ELF64 image with one PT_LOAD and one PT_NOTE.</summary>
    private static byte[] Image(ulong firstAddress, int programHeadersAt)
    {
        const int noteAt = 1024;
        byte[] note = [4, 0, 0, 0, 8, 0, 0, 0, 3, 0, 0, 0, .. "GNU\0"u8, .. Convert.FromHexString(BuildId)];

        byte[] image = new byte[8192];
        new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2 }.CopyTo(image, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(32), (ulong)programHeadersAt);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(56), 2);
        WriteSegment(image.AsSpan(programHeadersAt), type: 1, offset: 0, firstAddress, (ulong)image.Length);
        WriteSegment(image.AsSpan(programHeadersAt + 56), type: 4, noteAt, firstAddress + noteAt, (ulong)note.Length);
        note.CopyTo(image, noteAt);
        return image;
    }

    private static void WriteSegment(Span<byte> at, uint type, ulong offset, ulong address, ulong size)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(at, type);
        BinaryPrimitives.WriteUInt64LittleEndian(at[8..], offset);
        BinaryPrimitives.WriteUInt64LittleEndian(at[16..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(at[32..], size);
        BinaryPrimitives.WriteUInt64LittleEndian(at[40..], size);
        BinaryPrimitives.WriteUInt64LittleEndian(at[48..], 4);
    }
}
