using System;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaEdit.CodeCompletion;
using PlanViewer.App;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The keyword list and the keys and places around it. Typing GO and Enter used to leave
/// "GOSELECT" on one line: with the list open and GO on top of it, Enter accepted GO over itself
/// and swallowed the key. And the list opened on words typed inside a comment or a string.
/// </summary>
public class EditorCompletionEnterTests
{
    private static QuerySessionControl NewSession(out MainWindow window)
    {
        var w = new MainWindow();
        window = w;
        w.Show();
        w.NewQuery_Click(w, new RoutedEventArgs());
        Dispatcher.UIThread.RunJobs();
        return w.FindControl<TabControl>("MainTabControl")!.Items
            .OfType<TabItem>()
            .Select(tab => tab.Content)
            .OfType<QuerySessionControl>()
            .Last();
    }

    /// <summary>The text is already in the editor; the list opens on the last letter typed.</summary>
    private static void TypeLastLetter(QuerySessionControl session, string text)
    {
        session.QueryEditor.Text = text;
        session.QueryEditor.CaretOffset = text.Length;
        session.OnTextEntered(session, new TextInputEventArgs { Text = text[^1].ToString() });
    }

    private static KeyEventArgs Enter() =>
        new() { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };

    private static CompletionWindow OpenWindow(QuerySessionControl session) =>
        (CompletionWindow)typeof(QuerySessionControl)
            .GetField("_completionWindow", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;

    [Theory]
    [InlineData("GO")]
    [InlineData("go")]
    [InlineData("Go")]
    public void EnterOnAWordThatIsAlreadyTheHighlightedItemClosesTheListAndLeavesTheKeyForTheEditor(string typed)
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession(out _);
            TypeLastLetter(session, typed);
            Assert.True(session.IsCompletionOpen, "the keyword list should be open on 'GO'");

            var key = Enter();
            session.QueryEditor.RaiseEvent(key);

            Assert.False(session.IsCompletionOpen, "Enter closes the list");
            Assert.False(key.Handled, "the key is left for the editor to break the line");
            Assert.Equal(typed, session.QueryEditor.Text);
        });
    }

    [Fact]
    public void EnterWithNothingHighlightedClosesTheListAndLeavesTheKeyForTheEditor()
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession(out _);
            TypeLastLetter(session, "sel");
            Assert.True(session.IsCompletionOpen);
            OpenWindow(session).CompletionList.SelectedItem = null;

            var key = Enter();
            session.QueryEditor.RaiseEvent(key);

            Assert.False(session.IsCompletionOpen);
            Assert.False(key.Handled);
            Assert.Equal("sel", session.QueryEditor.Text);
        });
    }

    [Fact]
    public void EnterOnAnItemThatDiffersFromWhatIsTypedLeavesTheListToAcceptIt()
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession(out _);
            TypeLastLetter(session, "sel");
            Assert.True(session.IsCompletionOpen);
            var list = OpenWindow(session).CompletionList;
            list.SelectedItem = list.CompletionData.First(d => d.Text == "SELECT");

            session.QueryEditor.RaiseEvent(Enter());

            Assert.True(session.IsCompletionOpen, "the list stays for the editor's own handling to accept SELECT");
        });
    }

    [Theory]
    [InlineData("-- sel")]
    [InlineData("SELECT 1 -- sel")]
    [InlineData("/* sel")]
    [InlineData("/* a */ /* sel")]
    [InlineData("SELECT 'sel")]
    [InlineData("SELECT 'it''s sel")]
    public void TheListDoesNotOpenInsideACommentOrAString(string text)
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession(out _);
            TypeLastLetter(session, text);
            Assert.False(session.IsCompletionOpen);
        });
    }

    [Theory]
    [InlineData("sel")]
    [InlineData("-- done\nsel")]
    [InlineData("/* done */ sel")]
    [InlineData("SELECT 'done' sel")]
    [InlineData("SELECT 'a -- b' sel")]
    public void TheListStillOpensOnCode(string text)
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession(out _);
            TypeLastLetter(session, text);
            Assert.True(session.IsCompletionOpen);
        });
    }

    [Fact]
    public void TheBatchSeparatorColourIsTheLastLineTransformer()
    {
        HeadlessUi.Run(() =>
        {
            var session = NewSession(out _);
            var transformers = session.QueryEditor.TextArea.TextView.LineTransformers;

            Assert.Single(transformers.OfType<BatchSeparatorColorizer>());
            Assert.IsType<BatchSeparatorColorizer>(transformers[^1]);
        });
    }
}
