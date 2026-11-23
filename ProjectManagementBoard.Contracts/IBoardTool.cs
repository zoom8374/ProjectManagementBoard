using System.Windows;

namespace ProjectManagementBoard.Contracts
{
    /// <summary>
    /// Entry point of a tool DLL. The board finds every public, parameterless-constructor class implementing this
    /// interface in <c>Plugins\**\*.dll</c> and lists it under "+ 새 관리 툴". One instance of this class is a
    /// factory: each card created from it gets its own <see cref="IBoardToolInstance"/>.
    /// </summary>
    public interface IBoardTool
    {
        /// <summary>Stable unique id (e.g. "memo"). Saved in the project file to find the tool again — never change it.</summary>
        string Id { get; }

        /// <summary>Name shown in the tool picker and as the default card title.</summary>
        string DisplayName { get; }

        /// <summary>One-line description shown in the tool picker.</summary>
        string Description { get; }

        /// <summary>Creates the content for one new card.</summary>
        IBoardToolInstance CreateInstance();
    }

    /// <summary>The live content of one card. Must be a WPF element so it zooms/moves/resizes with the board.</summary>
    public interface IBoardToolInstance
    {
        /// <summary>The element docked into the card. It is sized by the card (stretch), so don't set a fixed Width/Height.</summary>
        FrameworkElement View { get; }

        /// <summary>Serializes the tool's own data (e.g. memo text) for the board project file. Return "" if there is none.</summary>
        string SaveState();

        /// <summary>Restores what <see cref="SaveState"/> returned. Called once, right after creation, only when a saved state exists.</summary>
        void LoadState(string state);
    }

    /// <summary>
    /// Optional, implemented next to <see cref="IBoardTool"/>: the size (board units, title row included) of a newly
    /// added card for this tool. Without it the board uses its default card size.
    /// </summary>
    public interface IBoardToolDefaultSize
    {
        double DefaultWidth { get; }
        double DefaultHeight { get; }
    }

    /// <summary>
    /// Optional, implemented next to <see cref="IBoardToolInstance"/>: lets the tool ask the board to resize its card, e.g. to
    /// open an extra panel without squeezing the rest of its view. The board applies it with its usual eased resize.
    /// </summary>
    public interface IBoardToolResizeRequest
    {
        /// <summary>Raised with the change of the card's size in board units (X = width, Y = height; negative shrinks).</summary>
        event EventHandler<Vector>? ResizeRequested;
    }

    /// <summary>
    /// Optional, implemented next to <see cref="IBoardTool"/>: the extension of this tool's individually saved files, e.g. ".pmmo".
    /// Keep it short (3–4 letters after the dot) and different from every other tool's, since the extension is how a file shows
    /// which tool it belongs to. Like <see cref="IBoardTool.Id"/>, never change it once files exist.
    /// </summary>
    public interface IBoardToolFileExtension
    {
        string FileExtension { get; }
    }

    /// <summary>
    /// Optional, implemented next to <see cref="IBoardToolInstance"/>: the tool's content (everything but the card title) can
    /// change its font size. The card then shows − / + buttons that call <see cref="ChangeFontSize"/>; the tool keeps the
    /// size in its own <see cref="IBoardToolInstance.SaveState"/> data.
    /// </summary>
    public interface IBoardToolFontSize
    {
        /// <summary>Makes the content font one step bigger (+1) or smaller (-1); the tool clamps to its own limits.</summary>
        void ChangeFontSize(int step);
    }

    /// <summary>
    /// Optional, implemented next to <see cref="IBoardTool"/>: the small icon shown for the tool in "+ 새 관리 툴".
    /// Without it the board shows a generic document icon.
    /// </summary>
    public interface IBoardToolIcon
    {
        /// <summary>One Segoe MDL2 Assets glyph, e.g. "\uE787" (calendar).</summary>
        string IconGlyph { get; }

        /// <summary>Background of the icon tile, "#RRGGBB".</summary>
        string IconColor { get; }
    }

    /// <summary>
    /// Optional, implemented next to <see cref="IBoardToolInstance"/>: tells the tool which project file (*.pmb) the board has
    /// open, so the tool can keep big files (captures, attachments) in the project's files folder instead of its state.
    /// Called right after <see cref="IBoardToolInstance.LoadState"/> and again whenever the project file changes (open, new,
    /// save as) or its edit permission changes. Store paths relative to <see cref="BoardProjectFiles.FolderOf"/> so the
    /// project can move (another PC, a NAS drive letter) together with its folder.
    /// </summary>
    public interface IBoardToolProjectFile
    {
        /// <param name="projectFilePath">Full path of the open *.pmb, or null while the project has never been saved.</param>
        /// <param name="readOnly">True when someone else is editing the shared project: the tool must not add or remove files.</param>
        void SetProjectFile(string? projectFilePath, bool readOnly);
    }

    /// <summary>Where a project keeps its big files: next to "A.pmb" the folder "A.files" (copied along by 다른 이름으로 저장).</summary>
    public static class BoardProjectFiles
    {
        public const string FolderSuffix = ".files";

        /// <summary>"D:\P\A.pmb" → "D:\P\A.files".</summary>
        public static string FolderOf(string projectFilePath) =>
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(projectFilePath) ?? "",
                                   System.IO.Path.GetFileNameWithoutExtension(projectFilePath) + FolderSuffix);
    }
}
