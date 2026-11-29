// Decision 0019 (P7): the controls' answer to a view model's question: the ConfirmRequested event first; a MessageBox when no handler
// answered.
using System.Windows;

namespace PiSharp.Desktop.Panels.Common;

internal static class PanelConfirm
{
    public static async Task<bool> AskAsync(FrameworkElement owner, EventHandler<ConfirmRequestEventArgs>? handlers, ConfirmRequestEventArgs request)
    {
        handlers?.Invoke(owner, request);
        if (request.Answered) return await request.AnswerAsync();
        var window = Window.GetWindow(owner);
        var image = request.IsDestructive ? MessageBoxImage.Warning : MessageBoxImage.Question;
        var answer = window is not null
            ? MessageBox.Show(window, request.Message, request.Title, MessageBoxButton.YesNo, image, MessageBoxResult.No)
            : MessageBox.Show(request.Message, request.Title, MessageBoxButton.YesNo, image, MessageBoxResult.No);
        return answer == MessageBoxResult.Yes;
    }
}
