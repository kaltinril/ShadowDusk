#nullable enable

using System.Globalization;
using System.Runtime.InteropServices;
using ShadowDusk.Core;

namespace ShadowDusk.Integration.Tests.Dxc;

/// <summary>
/// Mapped-image lookups racing garbage collections, in a child process: a lookup that runs managed
/// code under the dynamic linker's lock freezes the whole process, so only the parent's watchdog
/// can report it.
/// </summary>
internal static class ElfImagesGcProbe
{
    public const string ProbeArgument = "--elf-images-gc-probe";

    public static int Run(string seconds)
    {
        DateTime stop = DateTime.UtcNow + TimeSpan.FromSeconds(double.Parse(seconds, CultureInfo.InvariantCulture));
        IntPtr address = NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "malloc");
        int lookups = 0, misses = 0;

        IEnumerable<Thread> lookers = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            while (DateTime.UtcNow < stop)
            {
                if (ElfImages.ImageContaining(address) is null)
                    Interlocked.Increment(ref misses);
                Interlocked.Increment(ref lookups);
            }
        }));

        // Allocation-triggered collections as well as GC.Collect: they reach the collector through
        // different runtime frames, and only some of those are unwound with the linker's lock.
        IEnumerable<Thread> collectors = Enumerable.Range(0, 4).Select(i => new Thread(() =>
        {
            while (DateTime.UtcNow < stop)
            {
                for (int n = 0; n < 100; n++)
                    GC.KeepAlive(new byte[16 * 1024]);
                if (i == 0)
                    GC.Collect(0);
            }
        }));

        Thread[] threads = [.. lookers, .. collectors];
        foreach (Thread t in threads) t.Start();
        foreach (Thread t in threads) t.Join();

        Console.WriteLine($"ELFPROBE lookups={lookups} misses={misses} collections={GC.CollectionCount(0)}");
        return 0;
    }
}
