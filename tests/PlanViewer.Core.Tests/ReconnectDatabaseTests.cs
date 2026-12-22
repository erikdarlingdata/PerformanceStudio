using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Controls;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The database the connection dialog hands back is the one a tab is on afterwards, also when the
/// new server's list holds the database the tab was on before (#888).
/// </summary>
public class ReconnectDatabaseTests
{
    private static readonly string[] Databases = ["master", "model", "StackOverflow2013"];

    private static ServerConnection Windows(string name) =>
        new() { Id = name, ServerName = name, DisplayName = name };

    [Theory]
    [InlineData("tcp:127.0.0.1,1")]
    [InlineData("tcp:127.0.0.1,2")]
    public void AReconnectedQueryTabIsOnTheDatabaseTheDialogReturned(string newServer)
    {
        HeadlessUi.Run(() =>
        {
            var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
            session.ServerMetadataFetcher = (_, _) => Task.FromResult(new ServerMetadata());
            session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(new DatabaseMetadata());
            session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
            var picker = session.FindControl<ComboBox>("DatabaseBox")!;

            Wait(session.UseConnectionAsync(Windows("tcp:127.0.0.1,1"), "StackOverflow2013", [.. Databases]));
            Assert.Equal("StackOverflow2013", picker.SelectedItem);

            Wait(session.UseConnectionAsync(Windows(newServer), "model", [.. Databases]));

            Assert.Equal("model", picker.SelectedItem);
            var text = (string)typeof(QuerySessionControl)
                .GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session)!;
            var connection = new SqlConnectionStringBuilder(text);
            Assert.Equal("model", connection.InitialCatalog);
            Assert.Equal(newServer, connection.DataSource);

            // A pick made after the reconnect still counts.
            picker.SelectedItem = "master";
            Assert.Equal("master", Catalog(session));
        });
    }

    [Theory]
    [InlineData("tcp:127.0.0.1,1", false)]
    [InlineData("tcp:127.0.0.1,2", false)]
    [InlineData("tcp:127.0.0.1,1", true)]
    [InlineData("tcp:127.0.0.1,2", true)]
    public void AReconnectedPlanTabIsOnTheDatabaseTheDialogReturned(string newServer, bool adopt)
    {
        HeadlessUi.Run(() =>
        {
            var credentials = new InMemoryCredentialService();
            var viewer = new PlanViewerControl();
            viewer.SetConnectionServices(credentials, new ConnectionStore());
            var picker = viewer.FindControl<ComboBox>("PlanDatabaseBox")!;

            void Connect(string server, string database)
            {
                if (adopt)
                    viewer.AdoptConnection(Windows(server), database, [.. Databases]);
                else
                    viewer.UsePlanConnection(Windows(server), database, [.. Databases], credentials);
            }

            Connect("tcp:127.0.0.1,1", "StackOverflow2013");
            Assert.Equal("StackOverflow2013", picker.SelectedItem);

            Connect(newServer, "model");

            Assert.Equal("model", picker.SelectedItem);
            var connection = new SqlConnectionStringBuilder(viewer.ConnectionString);
            Assert.Equal("model", connection.InitialCatalog);
            Assert.Equal(newServer, connection.DataSource);

            picker.SelectedItem = "master";
            Assert.Equal("master", new SqlConnectionStringBuilder(viewer.ConnectionString).InitialCatalog);
        });
    }

    [Fact]
    public void ADatabaseNotInTheListStaysTheQueryTabsDatabaseWithNoneShownAsPicked()
    {
        HeadlessUi.Run(() =>
        {
            var session = OfflineSession();
            var picker = session.FindControl<ComboBox>("DatabaseBox")!;
            Wait(session.UseConnectionAsync(Windows("tcp:127.0.0.1,1"), "model", [.. Databases]));

            Wait(session.UseConnectionAsync(Windows("tcp:127.0.0.1,1"), "Gone", [.. Databases]));

            Assert.Null(picker.SelectedItem);
            Assert.Equal("Gone", Catalog(session));
        });
    }

    [Fact]
    public void ADatabaseNotInTheListStaysThePlanTabsDatabaseWithNoneShownAsPicked()
    {
        HeadlessUi.Run(() =>
        {
            var credentials = new InMemoryCredentialService();
            var viewer = new PlanViewerControl();
            viewer.SetConnectionServices(credentials, new ConnectionStore());
            var picker = viewer.FindControl<ComboBox>("PlanDatabaseBox")!;
            viewer.UsePlanConnection(Windows("tcp:127.0.0.1,1"), "model", [.. Databases], credentials);

            viewer.UsePlanConnection(Windows("tcp:127.0.0.1,1"), "Gone", [.. Databases], credentials);

            Assert.Null(picker.SelectedItem);
            Assert.Equal("Gone", new SqlConnectionStringBuilder(viewer.ConnectionString).InitialCatalog);
        });
    }

    [Fact]
    public void AQueryTabStillTakesPicksAfterAListThatFailedToFill()
    {
        HeadlessUi.Run(() =>
        {
            var session = OfflineSession();
            var picker = session.FindControl<ComboBox>("DatabaseBox")!;
            Assert.ThrowsAny<Exception>(() => Wait(session.UseConnectionAsync(
                Windows("tcp:127.0.0.1,1"), "model", new ThrowingList())));

            picker.ItemsSource = Databases;
            picker.SelectedItem = "master";

            Assert.Equal("master", Catalog(session));
        });
    }

    [Fact]
    public void APlanTabStillTakesPicksAfterAListThatFailedToFill()
    {
        HeadlessUi.Run(() =>
        {
            var credentials = new InMemoryCredentialService();
            var viewer = new PlanViewerControl();
            viewer.SetConnectionServices(credentials, new ConnectionStore());
            var picker = viewer.FindControl<ComboBox>("PlanDatabaseBox")!;
            Assert.ThrowsAny<Exception>(() => viewer.UsePlanConnection(
                Windows("tcp:127.0.0.1,1"), "model", new ThrowingList(), credentials));

            picker.ItemsSource = Databases;
            picker.SelectedItem = "master";

            Assert.Equal("master", new SqlConnectionStringBuilder(viewer.ConnectionString).InitialCatalog);
        });
    }

    private static QuerySessionControl OfflineSession()
    {
        var session = new QuerySessionControl(new InMemoryCredentialService(), new ConnectionStore());
        session.ServerMetadataFetcher = (_, _) => Task.FromResult(new ServerMetadata());
        session.DatabaseMetadataFetcher = (_, _, _) => Task.FromResult(new DatabaseMetadata());
        session.ServerUtcOffsetFetcher = (_, _) => Task.CompletedTask;
        return session;
    }

    private static string Catalog(QuerySessionControl session)
    {
        var text = (string)typeof(QuerySessionControl)
            .GetField("_connectionString", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;
        return new SqlConnectionStringBuilder(text).InitialCatalog;
    }

    /// <summary>A database list that cannot be read.</summary>
    private sealed class ThrowingList : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index] => throw new InvalidOperationException("unreadable");
        public IEnumerator<string> GetEnumerator() => throw new InvalidOperationException("unreadable");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static void Wait(Task task)
    {
        while (!task.IsCompleted)
            Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }
}
