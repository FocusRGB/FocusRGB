namespace FocusRgb.App.ViewModels.Items
{
    [Flags]
    internal enum EditorDrafts
    {
        None = 0,
        Settings = 1,
        FocusLibrary = 2,
        Profiles = 4,
        Layouts = 8,
        All = Settings | FocusLibrary | Profiles | Layouts
    }
}
