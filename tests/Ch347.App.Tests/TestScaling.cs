using System.Reflection;
using Avalonia.Controls;

namespace Ch347.App.Tests;

/// <summary>Windows display scaling, which the headless window has no setting for.</summary>
static class TestScaling
{
    public static void Set(Window w, double scale)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object impl = typeof(TopLevel).GetProperty("PlatformImpl", all)!.GetValue(w)!;
        impl.GetType().GetField("<RenderScaling>k__BackingField", all)!.SetValue(impl, scale);
        (impl.GetType().GetProperty("ScalingChanged", all)!.GetValue(impl) as Action<double>)?.Invoke(scale);
        if (w.RenderScaling != scale) throw new InvalidOperationException("scaling not set");
    }
}
