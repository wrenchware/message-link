using System.ComponentModel;

namespace MessageLink.App;

// The name on the composer's reply strip: who the reply answers (ConversationViewModel.ReplyStripName), worked out again
// when the reply changes and on each render of the history, so a restored draft's "Reply" becomes a name once its message
// loads, and a name that arrives later replaces "Original message".
public sealed partial class ConversationView
{
    private void InitializeReplyStrip()
    {
        void ReplyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Composer.ReplyId)) UpdateReplyAuthor();
        }
        void Rendered(object? sender, bool preserveAnchor) => UpdateReplyAuthor();
        Composer.PropertyChanged += ReplyChanged;
        History.HistoryChanged += Rendered;
        OnClose(() =>
        {
            Composer.PropertyChanged -= ReplyChanged;
            History.HistoryChanged -= Rendered;
        });
        UpdateReplyAuthor();
    }

    private void UpdateReplyAuthor()
    {
        if (closed || Composer.ReplyId is not { } id || Composer.ChatId is not { } chat) return;
        ReplyAuthor.Text = History.ReplyStripName(chat, id);
    }
}
