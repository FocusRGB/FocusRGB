using FocusRgb.App.ViewModels.Items;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using FocusRgb.Core.Commands;
using FocusRgb.Core.Configuration;
using FocusRgb.Core.Rendering;
using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels.Pages
{
    internal sealed class LayoutSelection
    {
        internal HashSet<int> Members { get; } = [];
        internal int Index { get; set; }

        internal void Select(NativeLayout draft, int index, bool toggle = false, bool context = false)
        {
            if (context && Members.Contains(index))
            {
                Index = index;
                return;
            }
            if (!toggle)
            {
                Members.Clear();
            }
            Index = index;
            if (draft.Strips.ElementAtOrDefault(index)?.Placement is not null && !Members.Add(index))
            {
                Members.Remove(index);
                Index = Members.LastOrDefault(-1);
            }
        }

        internal void SelectArea(IEnumerable<int> hits, Func<int, LayoutGroup?> groupOf)
        {
            Members.Clear();
            Members.UnionWith(hits);
            Index = Members.LastOrDefault(-1);
            if (groupOf(Index) is { } group && Members.All(i => groupOf(i) == group))
            {
                Members.Clear();
                Members.Add(Index);
            }
        }

    }
}
