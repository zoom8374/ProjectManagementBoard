using System.Text.Json;
using System.Windows;
using ProjectManagementBoard.Contracts;

namespace AttachTool
{
    /// <summary>
    /// Entry point the board discovers in Plugins\AttachTool\AttachTool.dll: files are uploaded to the NAS (WebDAV) and the card
    /// keeps their links; double-click opens the NAS file. The NAS address and login are per user (see <see cref="NasSettings"/>).
    /// </summary>
    public class AttachBoardTool : IBoardTool, IBoardToolDefaultSize, IBoardToolIcon, IBoardToolFileExtension
    {
        public string Id => "attach";                // saved in project files: never change it
        public string DisplayName => "첨부파일";
        public string Description => "파일을 NAS에 올리고 링크로 보관 · 더블클릭하면 NAS의 파일을 열어요";

        public string IconGlyph => "";         // attach
        public string IconColor => "#ED7D31";

        public string FileExtension => ".pmat";      // individually saved files ('관리 툴 개별 저장'); never change it

        public double DefaultWidth => 380;
        public double DefaultHeight => 400;

        public IBoardToolInstance CreateInstance() => new Instance();

        private sealed class Instance : IBoardToolInstance, IBoardToolFontSize, IDisposable
        {
            private static readonly JsonSerializerOptions Options = new();
            private AttachView _view = new(new AttachState());

            public FrameworkElement View => _view;

            public string SaveState() => JsonSerializer.Serialize(_view.Snapshot(), Options);

            public void LoadState(string state)
            {
                AttachState? parsed;
                try { parsed = JsonSerializer.Deserialize<AttachState>(state, Options); }
                catch (JsonException) { return; }   // unreadable state: keep the empty card
                if (parsed == null) return;
                _view.Dispose();
                _view = new AttachView(parsed);
            }

            public void ChangeFontSize(int step) => _view.ChangeFontSize(step);

            public void Dispose() => _view.Dispose();
        }
    }
}
