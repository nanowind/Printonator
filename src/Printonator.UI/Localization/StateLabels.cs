using Printonator.Core.Models;

namespace Printonator.UI.Localization;

/// <summary>
/// Nhãn trạng thái job cho UI — trước đây là <c>PrintJob.StateText</c> trả enum thô
/// ("Queued/Converting/Spooling") nên UI 5 ngôn ngữ hiện chữ tiếng Anh. Bảng tra đặt ở UI
/// (Core không nên biết chuỗi hiển thị); jobs của lô đang chạy nên tra thẳng theo enum.
/// </summary>
public static class StateLabels
{
    public static string Text(JobState state) => L10n.S(state switch
    {
        JobState.Queued => Keys.State.Queued,
        JobState.AwaitingApproval => Keys.State.AwaitingApproval,
        JobState.Converting => Keys.State.Converting,
        JobState.Spooling => Keys.State.Spooling,
        JobState.Done => Keys.State.Done,
        JobState.Error => Keys.State.Error,
        JobState.Cancelled => Keys.State.Cancelled,
        _ => Keys.State.Queued,
    });
}
