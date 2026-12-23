using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// A greyed schema menu item says why on hover. A tooltip does not show on a disabled control
/// unless ToolTip.ShowOnDisabled is set, so these hover the item and look for an open tooltip.
/// </summary>
public class GreyedSchemaItemTests
{
    private static PlanNode Scan(string? linkedServer) => new()
    {
        PhysicalOp = "Table Scan", LogicalOp = "Table Scan", ObjectName = "dbo.t", SchemaName = "dbo",
        ServerName = linkedServer
    };

    [Theory]
    [InlineData(null)]
    [InlineData("elsewhere")]
    public void ADisabledItemOfTheOperatorMenuShowsItsReasonOnHover(string? linkedServer)
    {
        var expected = linkedServer == null
            ? "Connect to a server first"
            : SchemaQueryService.LinkedServerLookupMessage;

        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            var menu = (ContextMenu)typeof(PlanViewerControl)
                .GetMethod("BuildNodeContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(viewer, [Scan(linkedServer)])!;
            var window = new Window { Content = viewer, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                viewer.ContextMenu = menu;
                viewer.RaiseEvent(new ContextRequestedEventArgs());
                Dispatcher.UIThread.RunJobs();

                foreach (var start in new[] { "Show Indexes", "Show Table Definition" })
                {
                    var item = menu.Items.OfType<MenuItem>().Single(i => ((string)i.Header!).StartsWith(start));
                    Assert.False(item.IsEnabled);
                    Hover(item);
                    Assert.True(ToolTip.GetIsOpen(item), $"no tooltip opened on {start}");
                    Assert.Equal(expected, ToolTip.GetTip(item));
                }
            }
            finally
            {
                menu.Close();
                window.Close();
            }
        });
    }

    [Fact]
    public void ADisabledItemOfTheEditorMenuShowsItsReasonOnHover()
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(QuerySessionControl).GetField("_connectionString", hidden)!
                .SetValue(session, "Server=tcp:127.0.0.1,1;Integrated Security=True");
            var window = new Window { Content = session, Width = 1280, Height = 800 };
            window.Show();
            var menu = session.QueryEditor.TextArea.ContextMenu!;
            try
            {
                session.QueryEditor.Text = "SELECT * FROM srv.db.dbo.t;";
                session.QueryEditor.CaretOffset = session.QueryEditor.Text.IndexOf("dbo.t") + 4;
                Dispatcher.UIThread.RunJobs();
                session.QueryEditor.TextArea.RaiseEvent(new ContextRequestedEventArgs());
                Dispatcher.UIThread.RunJobs();

                var item = menu.Items.OfType<MenuItem>()
                    .Single(i => ((string)i.Header!).StartsWith("Show Indexes"));
                Assert.False(item.IsEnabled);
                Hover(item);
                Assert.True(ToolTip.GetIsOpen(item), "no tooltip opened");
                Assert.Equal(SchemaQueryService.LinkedServerLookupMessage, ToolTip.GetTip(item));
            }
            finally
            {
                menu.Close();
                window.Close();
            }
        });
    }

    [Fact]
    public void TheReasonIsGoneOnceAnOperatorMenuItemIsEnabledAgain()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new PlanViewerControl();
            var menu = (ContextMenu)typeof(PlanViewerControl)
                .GetMethod("BuildNodeContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(viewer, [Scan(null)])!;
            var window = new Window { Content = viewer, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                viewer.ContextMenu = menu;
                viewer.RaiseEvent(new ContextRequestedEventArgs());
                Dispatcher.UIThread.RunJobs();

                var items = menu.Items.OfType<MenuItem>()
                    .Where(i => ((string)i.Header!).StartsWith("Show ")).ToList();
                Assert.Equal(2, items.Count);
                Assert.All(items, item => Assert.Equal("Connect to a server first", ToolTip.GetTip(item)));

                menu.Close();
                viewer.ConnectionString = "Server=tcp:127.0.0.1,1;Integrated Security=True";
                viewer.RaiseEvent(new ContextRequestedEventArgs());
                Dispatcher.UIThread.RunJobs();

                Assert.All(items, item =>
                {
                    Assert.True(item.IsEnabled);
                    Assert.Null(ToolTip.GetTip(item));
                });
            }
            finally
            {
                menu.Close();
                window.Close();
            }
        });
    }

    [Fact]
    public void TheReasonIsGoneOnceAnEditorMenuItemIsEnabledAgain()
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(QuerySessionControl).GetField("_connectionString", hidden)!
                .SetValue(session, "Server=tcp:127.0.0.1,1;Integrated Security=True");
            var window = new Window { Content = session, Width = 1280, Height = 800 };
            window.Show();
            var menu = session.QueryEditor.TextArea.ContextMenu!;
            try
            {
                MenuItem Open(string sql)
                {
                    menu.Close();
                    session.QueryEditor.Text = sql;
                    session.QueryEditor.CaretOffset = sql.IndexOf("dbo.t") + 4;
                    Dispatcher.UIThread.RunJobs();
                    session.QueryEditor.TextArea.RaiseEvent(new ContextRequestedEventArgs());
                    Dispatcher.UIThread.RunJobs();
                    return menu.Items.OfType<MenuItem>()
                        .Single(i => ((string)i.Header!).StartsWith("Show Indexes"));
                }

                var item = Open("SELECT * FROM srv.db.dbo.t;");
                Assert.False(item.IsEnabled);
                Assert.Equal(SchemaQueryService.LinkedServerLookupMessage, ToolTip.GetTip(item));

                item = Open("SELECT * FROM dbo.t;");
                Assert.True(item.IsEnabled);
                Assert.Null(ToolTip.GetTip(item));
            }
            finally
            {
                menu.Close();
                window.Close();
            }
        });
    }

    private static void Hover(MenuItem item)
    {
        ToolTip.SetShowDelay(item, 0);
        var root = TopLevel.GetTopLevel(item)!;
        root.UpdateLayout();
        var middle = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), root)!.Value;
        root.MouseMove(middle);
        Dispatcher.UIThread.RunJobs();
    }
}
