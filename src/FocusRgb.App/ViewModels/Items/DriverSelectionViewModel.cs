using FocusRgb.Core.Protocol;

namespace FocusRgb.App.ViewModels.Items
{
    internal sealed class DriverSelectionViewModel(IReadOnlyList<DriverModel> devices, string[]? installed)
    {
        public HashSet<string> Selected { get; } = devices
            .Where(model => installed?.Contains(model.Id) ?? devices.Count == 1)
            .Select(model => model.Id).ToHashSet();

        public IEnumerable<DriverModel> Filter(string query) => devices.Where(model =>
            model.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || model.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
            || model.Type?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
    }
}
