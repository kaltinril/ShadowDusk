#nullable enable

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ShadowDusk.Core;

/// <summary>
/// Linux and Android: which ELF image the dynamic linker really mapped for a loaded library, and
/// its GNU build id, read from the MAPPED note segment (<c>dladdr</c>), never from a file. On Android a library is mapped straight out of the APK and has no file of its own, so
/// this is the only identity there is. Shared by <c>DxcLoader</c> (issue #289) and
/// <c>SpvcLoader</c>'s Android check (issue #350).
/// </summary>
internal static class ElfImages
{
    /// <summary>An ELF image as the dynamic linker mapped it.</summary>
    /// <param name="Path">The path the linker recorded (on Android, inside the APK).</param>
    /// <param name="BuildId">Its GNU build id as lowercase hex, or <c>null</c> if it has none.</param>
    internal readonly record struct ElfImage(string Path, string? BuildId);

    /// <summary>
    /// Linux and Android: the mapped ELF image that defines <paramref name="exportName"/> in
    /// the library <paramref name="handle"/> names, with the build id read from its mapped
    /// note segment (no file access: on Android the library has no file of its own), or
    /// <c>null</c> elsewhere or when the dynamic linker cannot be asked.
    /// </summary>
    internal static ElfImage? ImageOf(IntPtr handle, string exportName)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()) || handle == IntPtr.Zero)
            return null;

        return NativeLibrary.TryGetExport(handle, exportName, out IntPtr address)
            ? ImageContaining(address)
            : null;
    }

    /// <summary>
    /// Linux and Android: the mapped ELF image that contains <paramref name="address"/>
    /// (<c>dladdr</c>), or <c>null</c>. The caller keeps that image loaded.
    /// </summary>
    /// <remarks>
    /// Never use <c>dl_iterate_phdr</c> here: it calls back under the dynamic linker's lock, a
    /// managed callback waits there for a running garbage collection, and the collector's stack
    /// walk waits for that lock, so the process freezes (issue #504).
    /// </remarks>
    internal static unsafe ElfImage? ImageContaining(IntPtr address)
    {
        if (IntPtr.Size != 8 || ResolveDladdr() is not { } export)
            return null;

        var dladdr = (delegate* unmanaged[Cdecl]<IntPtr, DlInfo*, int>)export;
        DlInfo info;
        return dladdr(address, &info) == 0
            ? null
            : new ElfImage(Marshal.PtrToStringUTF8(info.FileName) ?? "", MappedBuildId(info.FileBase));
    }

    private static IntPtr? ResolveDladdr()
    {
        // The process's global scope first, then the libraries that define it by name: glibc's
        // libc.so.6 (libdl.so.2 before glibc 2.34), bionic's libdl.so.
        if (NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "dladdr", out IntPtr address))
            return address;

        foreach (string library in new[] { "libc.so.6", "libdl.so.2", "libdl.so" })
        {
            if (NativeLibrary.TryLoad(library, out IntPtr lib)
                && NativeLibrary.TryGetExport(lib, "dladdr", out address))
            {
                return address;
            }
        }

        return null;
    }

    /// <summary>
    /// The GNU build id of the 64-bit ELF image mapped at <paramref name="imageBase"/>, or
    /// <c>null</c> when it has none or its headers are not mapped there.
    /// </summary>
    internal static unsafe string? MappedBuildId(IntPtr imageBase)
    {
        const uint loadSegment = 1;   // PT_LOAD
        const uint noteSegment = 4;   // PT_NOTE
        const int smallestPage = 4096;

        var header = (Elf64Ehdr*)imageBase;
        if (!new ReadOnlySpan<byte>(header, 5).SequenceEqual("\u007fELF\u0002"u8))
            return null;

        // ELF does not promise that the program headers are mapped. The page holding the ELF
        // header is, and linkers put them right behind it; anywhere else could be unmapped memory.
        if (header->Phentsize != sizeof(Elf64Phdr)
            || header->Phoff > smallestPage
            || header->Phoff + (ulong)header->Phnum * (ulong)sizeof(Elf64Phdr) > smallestPage)
        {
            return null;
        }

        var segments = new ReadOnlySpan<Elf64Phdr>((byte*)imageBase + header->Phoff, header->Phnum);

        // The first PT_LOAD maps file offset 0 (the header) at the base, at a virtual address that
        // need not be 0, so the load bias is the base less that address.
        ulong? bias = null;
        foreach (Elf64Phdr segment in segments)
        {
            if (segment.Type == loadSegment)
            {
                bias = (ulong)imageBase - (segment.Vaddr - segment.Offset);
                break;
            }
        }

        if (bias is null)
            return null;

        foreach (Elf64Phdr segment in segments)
        {
            if (segment.Type != noteSegment || segment.Memsz is 0 or > (1 << 20))
                continue;

            var notes = new ReadOnlySpan<byte>((void*)(bias.Value + segment.Vaddr), (int)segment.Memsz);
            if (FindGnuBuildId(notes, segment.Align == 8 ? 8 : 4) is { } buildId)
                return buildId;
        }

        return null;
    }

    /// <summary><c>Dl_info</c> from <c>&lt;dlfcn.h&gt;</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DlInfo
    {
        public IntPtr FileName;
        public IntPtr FileBase;
        public IntPtr SymbolName;
        public IntPtr SymbolAddress;
    }

    /// <summary>The fields of <c>Elf64_Ehdr</c> that locate the program headers.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Elf64Ehdr
    {
        [FieldOffset(32)] public ulong Phoff;
        [FieldOffset(54)] public ushort Phentsize;
        [FieldOffset(56)] public ushort Phnum;
    }

    /// <summary><c>Elf64_Phdr</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Elf64Phdr
    {
        public uint Type;
        public uint Flags;
        public ulong Offset;
        public ulong Vaddr;
        public ulong Paddr;
        public ulong Filesz;
        public ulong Memsz;
        public ulong Align;
    }

    /// <summary>
    /// The GNU build id in one ELF note segment (<c>PT_NOTE</c>) as lowercase hex, or
    /// <c>null</c>. Shared by the file reader in <c>DxcNativeIdentity</c> and the mapped-image
    /// reader above, which hands it the segment as the dynamic linker mapped it.
    /// </summary>
    internal static string? FindGnuBuildId(ReadOnlySpan<byte> notes, int align)
    {
        const uint noteGnuBuildId = 3;      // NT_GNU_BUILD_ID

        for (int at = 0; at + 12 <= notes.Length;)
        {
            int nameSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(notes[at..]);
            int descSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(notes[(at + 4)..]);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(notes[(at + 8)..]);
            if (nameSize < 0 || descSize < 0)
                break;

            int nameAt = at + 12;
            long descAt = nameAt + AlignUp(nameSize, align);
            long next = descAt + AlignUp(descSize, align);
            if (descAt + descSize > notes.Length)
                break;

            if (type == noteGnuBuildId && nameSize == 4 && descSize > 0
                && notes.Slice(nameAt, 4).SequenceEqual("GNU\0"u8))
            {
                return Convert.ToHexString(notes.Slice((int)descAt, descSize)).ToLowerInvariant();
            }

            if (next <= at || next > notes.Length)
                break;
            at = (int)next;
        }

        return null;
    }

    private static long AlignUp(int value, int alignment) => ((long)value + alignment - 1) & ~((long)alignment - 1);
}
