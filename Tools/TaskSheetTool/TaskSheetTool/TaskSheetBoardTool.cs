using System.Text.Json;
using System.Windows;
using ProjectManagementBoard.Contracts;

namespace TaskSheetTool
{
    /// <summary>
    /// Entry point the board discovers in Plugins\TaskSheetTool\TaskSheetTool.dll: the PM task checklist in the layout of the
    /// team's Excel sheet (검사 파트 / 항목 / 업무 내용 / 완료 예정일 / 상태 / 비고 / 회의 메모), one dated sheet per tab.
    /// </summary>
    public class TaskSheetBoardTool : IBoardTool, IBoardToolDefaultSize, IBoardToolIcon, IBoardToolFileExtension
    {
        public string Id => "tasksheet";              // saved in project files: never change it
        public string DisplayName => "작업 체크리스트";
        public string IconGlyph => "\uE9D5";     // checklist
        public string IconColor => "#FFC000";

        public string FileExtension => ".pmts";      // individually saved files ('관리 툴 개별 저장'); never change it
        public string Description => "파트·항목별 업무, 완료 예정일, 상태(예정/진행중/완료/보류), 회의 메모 · 날짜별 시트 · 엑셀 가져오기";

        // Eight columns of the Excel layout need a wide card.
        public double DefaultWidth => 1320;
        public double DefaultHeight => 780;

        public IBoardToolInstance CreateInstance() => new Instance();

        private sealed class Instance : IBoardToolInstance
        {
            private static readonly JsonSerializerOptions Options = new();
            private TaskSheetView _view = new(new TaskSheetState());

            public FrameworkElement View => _view;

            public string SaveState() => JsonSerializer.Serialize(_view.Snapshot(), Options);

            public void LoadState(string state)
            {
                TaskSheetState? parsed;
                try { parsed = JsonSerializer.Deserialize<TaskSheetState>(state, Options); }
                catch (JsonException) { return; }   // unreadable state: keep the empty sheet
                if (parsed != null) _view = new TaskSheetView(parsed);
            }
        }
    }
}
