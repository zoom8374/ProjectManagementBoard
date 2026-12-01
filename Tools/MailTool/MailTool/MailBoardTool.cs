using System.Text.Json;
using System.Windows;
using ProjectManagementBoard.Contracts;

namespace MailTool
{
    /// <summary>
    /// Entry point the board discovers in Plugins\MailTool\MailTool.dll: mails exchanged with vendors, kept as screen captures
    /// (scroll capture of the web mail) together with the attachments that came with them. The files live in the project's
    /// files folder (IBoardToolProjectFile); the card state only holds the list and file names.
    /// </summary>
    public class MailBoardTool : IBoardTool, IBoardToolDefaultSize, IBoardToolIcon, IBoardToolFileExtension
    {
        public string Id => "mail";                  // saved in project files: never change it
        public string DisplayName => "메일·첨부";
        public string IconGlyph => "\uE715";     // mail
        public string IconColor => "#ED7D31";

        public string FileExtension => ".pmml";      // individually saved files ('관리 툴 개별 저장'); never change it
        public string Description => "업체 메일을 스크롤 캡쳐로 남기고 받은 첨부파일과 함께 관리 (파일은 프로젝트 옆 폴더에 저장)";

        public double DefaultWidth => 1240;
        public double DefaultHeight => 800;

        public IBoardToolInstance CreateInstance() => new Instance();

        private sealed class Instance : IBoardToolInstance, IBoardToolProjectFile, IBoardToolFontSize
        {
            public void ChangeFontSize(int step) => _view.ChangeFontSize(step);

            private static readonly JsonSerializerOptions Options = new();
            private MailView _view = new(new MailState());
            private string? _project;
            private bool _readOnly;

            public FrameworkElement View => _view;

            public string SaveState() => JsonSerializer.Serialize(_view.Snapshot(), Options);

            public void LoadState(string state)
            {
                MailState? parsed;
                try { parsed = JsonSerializer.Deserialize<MailState>(state, Options); }
                catch (JsonException) { return; }   // unreadable state: keep the empty list
                if (parsed == null) return;
                _view = new MailView(parsed);
                _view.SetProjectFile(_project, _readOnly);
            }

            public void SetProjectFile(string? projectFilePath, bool readOnly)
            {
                _project = projectFilePath;
                _readOnly = readOnly;
                _view.SetProjectFile(projectFilePath, readOnly);
            }
        }
    }
}
