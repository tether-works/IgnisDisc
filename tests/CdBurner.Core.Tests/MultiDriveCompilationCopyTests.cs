using System.Reflection;
using CdBurner.Core.Audio;
using CdBurner.Core.Burning;
using Xunit;

namespace CdBurner.Core.Tests;

public sealed class MultiDriveCompilationCopyTests
{
    [Fact]
    public void EachDrivesCopy_KeepsEveryAlbumTextAndTheFourChannelMark()
    {
        var source = new AudioCdCompilation();
        foreach (PropertyInfo text in AlbumTexts())
        {
            text.SetValue(source, "value of " + text.Name);
        }
        source.UpcEan = "0012345678905";
        source.AddTrack(new AudioCdTrackItem(1, "one.wav", "One", "Artist") { FourChannel = true });

        AudioCdCompilation copy = MultiDriveBurnCoordinator.CloneCompilationForDrive(source, driveDecoder: null);

        foreach (PropertyInfo text in AlbumTexts())
        {
            Assert.True(Equals(text.GetValue(source), text.GetValue(copy)), text.Name);
        }
        Assert.True(copy.Tracks[0].FourChannel);
    }

    // Read from the class, so a text added later is checked too.
    private static IEnumerable<PropertyInfo> AlbumTexts() =>
        typeof(AudioCdCompilation).GetProperties().Where(p => p.PropertyType == typeof(string) && p.CanWrite);
}
