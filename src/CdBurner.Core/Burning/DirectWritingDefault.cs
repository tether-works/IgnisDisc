using CdBurner.Core.Abstractions;
using CdBurner.Core.Primitives;

namespace CdBurner.Core.Burning;

/// <summary>
/// Which discs are burned with IgnisDisc's own drive commands unless the user picks the Windows writer. One rule for the
/// app's burn screens and the command line. A disc is listed here only after real burns on it read back identical; the
/// direct writer still hands a disc to the Windows writer, with the reason, whenever it stops before writing because the
/// drive or disc is not one it covers.
/// </summary>
public static class DirectWritingDefault
{
    /// <summary>True for a loaded disc of a type in <see cref="Covers"/>.</summary>
    public static bool Prefers(MediaStatusDto? status) =>
        status is { MediaPresent: true, IsLoading: false } && Covers(status.MediaType);

    /// <summary>
    /// The disc types burned directly by default.
    /// CD-R: data read back identical on two drive models (LG GP60NB50, three sessions; Lite-On iHAS124, 206 MB), and on
    /// the Lite-On the data phase ran at 15.9x against 4.7x through Windows' writer (2026-11-20).
    /// CD-RW: 24 MB and 690 MB and three sessions on the GP60NB50, 8 min 52 s against 12 min 42 s through Windows'
    /// writer for the same 690 MB image (2026-11-10).
    /// DVD-RW: Windows' writer formats every blank DVD-RW for overwriting and cannot add a session to one left open;
    /// direct drive commands keep it sequential, leave it open and add sessions (GP60NB50, Ritek DVD-RW, 2026-11-15).
    /// DVD-R, DVD+R, DVD+RW: read back identical on two drive models. GP60NB50: DVD-R Disc-At-Once and four sessions,
    /// DVD+R closed and three sessions, DVD+RW new and written over (2026-11-11 to 13). Lite-On iHAS124 (2026-12-07):
    /// DVD-R 1.52 GB after a test write, DVD+R 972 MB finalized, a new DVD+RW formatted and written, then written over.
    /// Dual-layer DVD+R / DVD-R data discs stay with the Windows writer by default (one drive model only so far).
    /// </summary>
    public static bool Covers(DiscMediaType media) =>
        media is DiscMediaType.CdR or DiscMediaType.CdRw or DiscMediaType.DvdMinusRw
            or DiscMediaType.DvdMinusR or DiscMediaType.DvdPlusR or DiscMediaType.DvdPlusRw;

    /// <summary>Shown when the default chose direct drive commands for a disc of type <paramref name="media"/>.</summary>
    public static string NoteFor(DiscMediaType media) => media switch
    {
        DiscMediaType.DvdMinusRw =>
            "DVD-RW: using direct drive commands, which keep it open for more sessions; Windows' writer would format it for overwriting.",
        DiscMediaType.CdR or DiscMediaType.CdRw or DiscMediaType.DvdMinusR or DiscMediaType.DvdPlusR or DiscMediaType.DvdPlusRw =>
            $"{media.GetDisplayName()}: using direct drive commands, which set the speed from the drive's own list and read every sector back.",
        _ => "Using direct drive commands."
    };
}
