using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameUI.UI.Hud
{
    /// <summary>Conventional slots. A game may use any other nonempty region name.</summary>
    public static class HudRegions
    {
        public const string TopLeft = "top-left";
        public const string TopCenter = "top-center";
        public const string TopRight = "top-right";
        public const string Center = "center";
        public const string BottomLeft = "bottom-left";
        public const string BottomCenter = "bottom-center";
        public const string BottomRight = "bottom-right";
    }

    /// <summary>Inset in panel pixels supplied by the owning game, e.g. from its safe-area policy.</summary>
    public readonly struct HudInsets
    {
        public readonly float Left, Top, Right, Bottom;
        public HudInsets(float left, float top, float right, float bottom)
        {
            Left = Math.Max(0, left); Top = Math.Max(0, top);
            Right = Math.Max(0, right); Bottom = Math.Max(0, bottom);
        }
    }

    /// <summary>
    /// One HUD instance for one panel/player. Owns only mounted views; gameplay supplies their content and state.
    /// This root and all descendants ignore picking so an informational HUD never captures pointer or focus.
    /// </summary>
    public sealed class HudComposition : IDisposable
    {
        private sealed class Entry
        {
            public string Id;
            public string Region;
            public int Order;
            public long Sequence;
            public VisualElement View;
        }

        private readonly VisualElement root;
        private readonly Dictionary<string, VisualElement> regions = new Dictionary<string, VisualElement>(StringComparer.Ordinal);
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly StyleSheet styleSheet;
        private long nextSequence;
        private bool disposed;

        public VisualElement Root => root;

        public HudComposition(VisualElement host, StyleSheet styleSheet = null)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (host.resourcesReleased) throw new ArgumentException("Host has been released.", nameof(host));
            this.styleSheet = styleSheet != null ? styleSheet : Resources.Load<StyleSheet>("GameUi/Hud");
            root = new VisualElement { name = "hud-composition", pickingMode = PickingMode.Ignore, focusable = false };
            root.AddToClassList("game-hud");
            if (this.styleSheet != null) root.styleSheets.Add(this.styleSheet);
            host.Add(root);
        }

        public void SetInsets(HudInsets insets)
        {
            RequireActive();
            root.style.left = insets.Left;
            root.style.top = insets.Top;
            root.style.right = insets.Right;
            root.style.bottom = insets.Bottom;
        }

        /// <summary>Mounts a stable game-owned id. Dispose the returned handle when its content leaves scope.</summary>
        public IDisposable Mount(string id, string region, int order, VisualElement view, bool visible = true)
        {
            RequireActive();
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A widget id is required.", nameof(id));
            if (string.IsNullOrWhiteSpace(region)) throw new ArgumentException("A region is required.", nameof(region));
            if (view == null) throw new ArgumentNullException(nameof(view));
            if (view.parent != null) throw new ArgumentException("View is already mounted.", nameof(view));
            if (entries.ContainsKey(id)) throw new ArgumentException("Duplicate widget id: " + id, nameof(id));
            var entry = new Entry { Id = id, Region = region, Order = order, Sequence = ++nextSequence, View = view };
            entries.Add(id, entry);
            PrepareNonInteractive(view);
            view.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            Region(region).Add(view);
            Sort(region);
            return new MountHandle(this, id, entry.Sequence);
        }

        public bool SetVisible(string id, bool visible)
        {
            RequireActive();
            if (!entries.TryGetValue(id, out var entry)) return false;
            entry.View.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            return true;
        }

        public bool SetOrder(string id, int order)
        {
            RequireActive();
            if (!entries.TryGetValue(id, out var entry)) return false;
            entry.Order = order;
            Sort(entry.Region);
            return true;
        }

        public bool Move(string id, string region, int order)
        {
            RequireActive();
            if (string.IsNullOrWhiteSpace(region)) throw new ArgumentException("A region is required.", nameof(region));
            if (!entries.TryGetValue(id, out var entry)) return false;
            var previous = entry.Region;
            entry.Region = region;
            entry.Order = order;
            Region(region).Add(entry.View);
            Sort(region);
            Prune(previous);
            return true;
        }

        public bool Unmount(string id)
        {
            RequireActive();
            return Remove(id, null);
        }

        private bool Remove(string id, long? sequence)
        {
            if (!entries.TryGetValue(id, out var entry) || sequence.HasValue && entry.Sequence != sequence.Value) return false;
            entries.Remove(id);
            if (root.resourcesReleased) return true;
            if (!entry.View.resourcesReleased) entry.View.RemoveFromHierarchy();
            Prune(entry.Region);
            return true;
        }

        private VisualElement Region(string name)
        {
            if (regions.TryGetValue(name, out var region)) return region;
            region = new VisualElement { name = "hud-region-" + name, pickingMode = PickingMode.Ignore, focusable = false };
            region.AddToClassList("game-hud__region");
            region.AddToClassList("game-hud__region--" + name);
            root.Add(region);
            regions.Add(name, region);
            return region;
        }

        private void Sort(string name)
        {
            var ordered = new List<Entry>();
            foreach (var entry in entries.Values) if (entry.Region == name) ordered.Add(entry);
            ordered.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Sequence.CompareTo(b.Sequence));
            var region = Region(name);
            foreach (var entry in ordered) region.Add(entry.View);
        }

        private void Prune(string name)
        {
            if (regions.TryGetValue(name, out var region) && region.childCount == 0)
            {
                regions.Remove(name);
                if (!region.resourcesReleased) region.RemoveFromHierarchy();
            }
        }

        private static void PrepareNonInteractive(VisualElement element)
        {
            element.pickingMode = PickingMode.Ignore;
            element.focusable = false;
            foreach (var child in element.Children()) PrepareNonInteractive(child);
        }

        private void RequireActive()
        {
            if (disposed) throw new ObjectDisposedException(nameof(HudComposition));
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            entries.Clear();
            regions.Clear();
            if (root.resourcesReleased) return;
            root.Clear();
            if (styleSheet != null) root.styleSheets.Remove(styleSheet);
            root.RemoveFromHierarchy();
        }

        private sealed class MountHandle : IDisposable
        {
            private HudComposition owner;
            private readonly string id;
            private readonly long sequence;
            public MountHandle(HudComposition owner, string id, long sequence)
            { this.owner = owner; this.id = id; this.sequence = sequence; }
            public void Dispose()
            {
                var target = owner;
                owner = null;
                if (target != null && !target.disposed) target.Remove(id, sequence);
            }
        }
    }
}
