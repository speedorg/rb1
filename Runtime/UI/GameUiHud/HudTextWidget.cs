using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace GameUI.UI.Hud
{
    /// <summary>A plain-text presenter. Set text from the game's state; this class stores no gameplay state.</summary>
    public sealed class HudTextWidget
    {
        private readonly Label heading;
        private readonly Label body;

        public VisualElement View { get; }

        public HudTextWidget(string role)
        {
            if (string.IsNullOrWhiteSpace(role)) throw new ArgumentException("A role is required.", nameof(role));
            View = new VisualElement { pickingMode = PickingMode.Ignore, focusable = false };
            View.AddToClassList("game-hud__card");
            View.AddToClassList("game-hud__card--" + role);
            heading = new Label { pickingMode = PickingMode.Ignore, focusable = false, enableRichText = false };
            heading.AddToClassList("game-hud__heading");
            body = new Label { pickingMode = PickingMode.Ignore, focusable = false, enableRichText = false };
            body.AddToClassList("game-hud__body");
            View.Add(heading);
            View.Add(body);
        }

        public void Set(string title, string text)
        {
            heading.text = title ?? string.Empty;
            heading.style.display = string.IsNullOrEmpty(title) ? DisplayStyle.None : DisplayStyle.Flex;
            body.text = text ?? string.Empty;
            body.style.display = string.IsNullOrEmpty(text) ? DisplayStyle.None : DisplayStyle.Flex;
        }

        public void SetLines(string title, IEnumerable<string> lines)
        {
            Set(title, lines == null ? string.Empty : string.Join("\n", lines));
        }
    }

    /// <summary>Common presentation roles; games choose IDs, ordering, visibility and content.</summary>
    public static class HudBuiltIns
    {
        public static HudTextWidget Objective() => new HudTextWidget("objective");
        public static HudTextWidget InteractionPrompt() => new HudTextWidget("interaction");
        public static HudTextWidget SquadStatus() => new HudTextWidget("squad");
        public static HudTextWidget Subtitle() => new HudTextWidget("subtitle");
        public static HudTextWidget Notification() => new HudTextWidget("notification");
        public static HudTextWidget Status() => new HudTextWidget("status");
        public static HudTextWidget Scoreboard() => new HudTextWidget("scoreboard");
    }
}
