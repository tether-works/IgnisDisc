using System.Runtime.CompilerServices;
using CdBurner.Core.Utilities;

namespace CdBurner.Core.Tests;

internal static class TestProcessPriority
{
    /// <summary>Stand-in tools run at normal priority, so a busy build machine does not starve them.</summary>
    [ModuleInitializer]
    internal static void KeepToolsAtNormalPriority() => BackgroundPriority.LowerExternalTools = false;
}
