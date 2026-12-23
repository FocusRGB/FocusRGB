using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FocusRgb.App.ViewModels.Pages
{
    public abstract class PageViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        protected static string RequiredName(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

        protected static string UniqueId(string name, IEnumerable<string> existingIds)
        {
            var stem = new string(name.ToLowerInvariant().Select(character =>
                char.IsAsciiLetterOrDigit(character) ? character : '-').ToArray()).Trim('-');
            if (string.IsNullOrEmpty(stem)) stem = "item";
            stem = stem.Length > 56 ? stem[..56].TrimEnd('-') : stem;
            var existing = existingIds.ToHashSet(StringComparer.Ordinal);
            var id = stem;
            var suffix = 2;
            while (existing.Contains(id)) id = $"{stem}-{suffix++}";
            return id;
        }

        protected void RaiseChanged(string? name) => PropertyChanged?.Invoke(this, new(name));

        protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
            {
                return false;
            }
            field = value;
            RaiseChanged(propertyName);
            return true;
        }
    }
}
