using Microsoft.Extensions.DependencyInjection;

namespace MessageLink.App;

// Drafts, and the conversation list's second line: which conversations have unsent text ("Draft: …", and the Drafts
// view). One for the process, so every conversation's draft is held once for the main composer, every conversation
// window's composer and the list; DI hands it to the main composer and the list, and ConversationWindows to each window's composer.
public partial class App
{
    // DraftOwners and ComposerDrafts are the client composition's (ClientPortRegistrations.AddClient), made once for every client it composes, so
    // AddListRowServices has nothing to add and is not implemented.

    // Nothing to start: the index is read by the list as it first loads (ChatListViewModel.LoadAsync), and the typing
    // line is watched by the main window once its list has rows (MainWindow.ListRows).
    partial void StartListRowServices(ServiceProvider provider) { }
}
