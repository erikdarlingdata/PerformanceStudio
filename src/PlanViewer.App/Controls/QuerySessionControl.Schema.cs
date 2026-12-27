using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Dialogs;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;
using TextMateSharp.Grammars;

namespace PlanViewer.App.Controls;

public partial class QuerySessionControl : UserControl
{
    private async Task ShowSchemaInfoAsync(SchemaInfoKind kind)
    {
        if (_contextMenuObject == null || _connectionString == null) return;

        /* Two names: the display one keeps the database part the user typed, the lookup one
           never has it. The lookups read catalog views, which belong to the connection's
           database, so an object in another database is looked up on a connection to that
           database (SchemaQueryService.ConnectionStringFor), not with a three-part name. */
        var objectName = _contextMenuObject.FullName;
        var lookupName = _contextMenuObject.LookupName;
        var database = _contextMenuObject.DatabaseName;
        SetStatus($"Fetching {kind} for {objectName}...", autoClear: false);

        try
        {
            string content;
            string tabLabel;

            switch (kind)
            {
                case SchemaInfoKind.Indexes:
                    content = await SchemaQueryService.FetchIndexScriptAsync(
                        _connectionString, _contextMenuObject.ScriptName, lookupName, database);
                    tabLabel = $"Indexes for {objectName}";
                    break;

                case SchemaInfoKind.TableDefinition:
                    content = await SchemaQueryService.FetchDefinitionScriptAsync(
                        _connectionString, _contextMenuObject.ScriptName, lookupName, database);
                    tabLabel = $"Table {objectName}";
                    break;

                case SchemaInfoKind.ObjectDefinition:
                    content = await SchemaQueryService.FetchDefinitionScriptAsync(
                        _connectionString, _contextMenuObject.ScriptName, lookupName, database);
                    tabLabel = $"Definition of {objectName}";
                    break;

                default:
                    return;
            }

            AddSchemaTab(tabLabel, content, isSql: true);
            SetStatus($"Loaded {kind} for {objectName}");
        }
        catch (Exception ex)
        {
            SetStatusFromException(ex, "Error: ");
            Debug.WriteLine($"Schema lookup error: {ex}");
        }
    }

    internal void AddSchemaTab(string label, string content, bool isSql)
    {
        var editor = new TextEditor
        {
            Text = content,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontSize = 13,
            ShowLineNumbers = true,
            Background = (IBrush)this.FindResource("BackgroundBrush")!,
            Foreground = (IBrush)this.FindResource("ForegroundBrush")!,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Padding = new Avalonia.Thickness(4)
        };

        if (isSql)
        {
            /* Same lifecycle as the query editor and the plan viewer's schema tabs (#546):
               install on attach, dispose on detach. The installation's tokenization model runs
               a thread that roots itself, so a tab closed without disposing leaked it. */
            TextMate.Installation? tm = null;
            editor.AttachedToVisualTree += (_, _) =>
            {
                if (tm != null) return;
                var registryOptions = new RegistryOptions(ThemeName.DarkPlus);
                tm = editor.InstallTextMate(registryOptions);
                tm.SetGrammar(registryOptions.GetScopeByLanguageId("sql"));
            };
            editor.DetachedFromVisualTree += (_, _) =>
            {
                tm?.Dispose();
                tm = null;
            };
            SqlColours.KeepOnResize(editor, () => tm);
        }

        // The text area takes the focus, not the editor around it, so it has the tab's label.
        Avalonia.Automation.AutomationProperties.SetName(editor.TextArea, label);

        // Context menu for read-only schema tabs
        var schemaCopy = new MenuItem { Header = "Copy" };
        schemaCopy.Click += async (_, _) =>
        {
            var sel = editor.TextArea.Selection;
            if (!sel.IsEmpty)
                await ClipboardHelper.TrySetTextAsync(this, sel.GetText());
        };
        var schemaCopyAll = new MenuItem { Header = "Copy All" };
        schemaCopyAll.Click += async (_, _) =>
            await ClipboardHelper.TrySetTextAsync(this, editor.Text);
        var schemaSelectAll = new MenuItem { Header = "Select All" };
        schemaSelectAll.Click += (_, _) => editor.SelectAll();
        editor.TextArea.ContextMenu = new ContextMenu
        {
            Items = { schemaCopy, schemaCopyAll, new Separator(), schemaSelectAll }
        };

        var headerText = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };

        var closeBtn = new Button
        {
            Content = "\u2715",
            MinWidth = 22, MinHeight = 22, Width = 22, Height = 22,
            Padding = new Avalonia.Thickness(0),
            FontSize = 11,
            Margin = new Avalonia.Thickness(6, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Avalonia.Thickness(0),
            Foreground = ForegroundToken,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { headerText, closeBtn }
        };

        var tab = new TabItem { Header = header, Content = editor };
        closeBtn.Tag = tab;
        AutomationProperties.SetName(closeBtn, "Close tab");
        closeBtn.Click += (s, _) =>
        {
            if (s is Button btn && btn.Tag is TabItem t)
                RemoveDocument(t);
        };

        AddDocument(tab);
        SelectDocument(tab);
    }

}
