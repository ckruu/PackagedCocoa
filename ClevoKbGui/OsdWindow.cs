namespace ClevoKbGui
{
    /// <summary>
    /// The OSD the rest of the app talks to. It hands every pill to the
    /// surface (a window) of the selected backdrop material and keeps one
    /// surface per material for the app's lifetime: a surface's material is
    /// fixed when the surface is created and is never switched afterwards.
    /// Switching the material on a window that has already shown pills
    /// crashed the app on this SDK build (see OsdSurface), so that operation
    /// no longer exists.
    ///
    /// One pill at a time across all surfaces. A pill that arrives for
    /// another material takes the current one off at once (no exit motion).
    /// This only follows a Settings change, so it is rare by nature.
    /// </summary>
    public sealed class OsdWindow
    {
        /// <summary>
        /// One pill. <see cref="Fallback"/> marks a state-less code fallback
        /// (Arg001 only, no ShowOSD line yet): a real ShowOSD pill of the same
        /// key may replace it inside the duplicate window.
        /// </summary>
        public sealed record Pill(string Key, string? Icon, string FullLabel, string CompactLabel, bool? Accent, bool Fallback = false);

        private readonly Dictionary<string, OsdSurface> _surfaces = new(StringComparer.Ordinal);
        private OsdSurface? _current;

        /// <summary>
        /// Shows ONE pill. If a pill is already on screen on the same
        /// surface it is replaced in place (content swap, resize to the new
        /// content, re-anchor, indicator sweep, timer reset); otherwise the
        /// entrance plays. Safe to call without awaiting; faults are logged,
        /// never thrown.
        /// </summary>
        public Task ShowPill(Pill pill, string style, string backdrop, string position, string animation)
        {
            var surface = SurfaceFor(backdrop);
            if (!ReferenceEquals(_current, surface))
            {
                _current?.DismissNow();
                _current = surface;
            }
            return surface.ShowPill(pill, style, position, animation);
        }

        /// <summary>
        /// Pre-warms the surface of the configured material at startup: creates
        /// the window, lets the backdrop attach and measures a sample pill while
        /// parked off-screen, so the first real pill does not pay the 150-460 ms
        /// window creation + backdrop attach cost. The surface is kept for the
        /// app's lifetime anyway (same as after a first pill), so steady-state
        /// memory is unchanged - only the allocation moves earlier.
        /// </summary>
        public Task Warm(string style, string backdrop, string position, string animation)
        {
            var surface = SurfaceFor(backdrop);
            _current ??= surface;
            return surface.Warm(style, position, animation);
        }

        private OsdSurface SurfaceFor(string backdrop)
        {
            string material = backdrop is "mica" or "micaAlt" or "none" ? backdrop : "acrylic";
            if (!_surfaces.TryGetValue(material, out var surface))
            {
                App.Log($"osd: new {material} window");
                surface = new OsdSurface(material);
                _surfaces[material] = surface;
            }
            return surface;
        }

        /// <summary>Closes every surface. The app keeps them for its lifetime; this is for tests and teardown.</summary>
        internal void CloseAll()
        {
            _current = null;
            foreach (var surface in _surfaces.Values)
            {
                surface.CloseForGood();
            }
            _surfaces.Clear();
        }
    }
}
