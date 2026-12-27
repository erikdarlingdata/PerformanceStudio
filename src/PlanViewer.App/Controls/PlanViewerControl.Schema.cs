using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit.TextMate;
using Microsoft.Data.SqlClient;
using PlanViewer.App.Helpers;
using PlanViewer.App.Services;
using PlanViewer.Core.Interfaces;
using PlanViewer.Core.Models;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    /// <summary>The name of an operator's object in the schema scripts.</summary>
    internal static TableName ScriptName(PlanNode node) =>
        SchemaQueryService.TableNameFromPlan(node.DatabaseName, node.SchemaName, node.ObjectName!);

    private static bool IsTempObject(PlanNode node)
    {
        var table = ScriptName(node).Name;

        // #temp tables, ##global temp, @table variables (which have no schema)
        if (table.StartsWith('#') || PlanAnalyzer.IsTableVariable(node))
            return true;

        // An internal worktable has no schema. A user table of the same name has one.
        return string.IsNullOrEmpty(node.SchemaName)
            && (table.Equals("Worktable", StringComparison.OrdinalIgnoreCase)
                || table.Equals("Worksort", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDataAccessOperator(PlanNode node)
    {
        var op = node.PhysicalOp;
        if (string.IsNullOrEmpty(op)) return false;

        // Modification operators and data access operators reference objects
        return op.Contains("Scan", StringComparison.OrdinalIgnoreCase)
            || op.Contains("Seek", StringComparison.OrdinalIgnoreCase)
            || op.Contains("Lookup", StringComparison.OrdinalIgnoreCase)
            || op.Contains("Insert", StringComparison.OrdinalIgnoreCase)
            || op.Contains("Update", StringComparison.OrdinalIgnoreCase)
            || op.Contains("Delete", StringComparison.OrdinalIgnoreCase)
            // Table Merge and Clustered Index Merge, not Merge Join or Merge Interval
            || op.EndsWith(" Merge", StringComparison.OrdinalIgnoreCase)
            || op.Contains("Spool", StringComparison.OrdinalIgnoreCase);
    }

    private void AddSchemaMenuItems(ContextMenu menu, PlanNode node)
    {
        if (string.IsNullOrEmpty(node.ObjectName) || IsTempObject(node))
            return;
        if (!IsDataAccessOperator(node))
            return;

        var objectName = node.ObjectName;
        /* The lookups read catalog views, which belong to the connection's database: an object
           the operator read from another database is looked up on a connection to that database,
           with a quoted schema.table name and no database part. */
        var lookupName = SchemaQueryService.LookupNameFromPlan(node.SchemaName, objectName);
        var lookupDatabase = node.DatabaseName;
        var scriptName = ScriptName(node);

        menu.Items.Add(new Separator());

        // A header takes an underscore as an access key, so each one is doubled
        var headerName = objectName.Replace("_", "__");

        var showIndexes = new MenuItem { Header = $"Show Indexes for {headerName}" };
        showIndexes.Click += async (_, _) => await FetchAndShowSchemaAsync("Indexes", objectName,
            cs => SchemaQueryService.FetchIndexScriptAsync(cs, scriptName, lookupName, lookupDatabase));
        menu.Items.Add(showIndexes);

        var showTableDef = new MenuItem { Header = $"Show Table Definition for {headerName}" };
        showTableDef.Click += async (_, _) => await FetchAndShowSchemaAsync("Table", objectName,
            cs => SchemaQueryService.FetchDefinitionScriptAsync(cs, scriptName, lookupName, lookupDatabase));
        menu.Items.Add(showTableDef);

        /* Disable the schema items when there is no connection, and when the object is on a linked
           server: the lookups run on the connected server, where a database of the same name is a
           different database or none. They stay in the menu so the reason shows in the tooltip,
           which a disabled item shows only with ShowOnDisabled. */
        var onLinkedServer = SchemaQueryService.IsLinkedServerObject(node.ServerName);
        ToolTip.SetShowOnDisabled(showIndexes, true);
        ToolTip.SetShowOnDisabled(showTableDef, true);

        menu.Opening += (_, _) =>
        {
            var tip = onLinkedServer ? SchemaQueryService.LinkedServerLookupMessage
                : ConnectionString == null ? "Connect to a server first"
                : null;
            foreach (var item in new[] { showIndexes, showTableDef })
            {
                item.IsEnabled = tip == null;
                ToolTip.SetTip(item, tip);
            }
        };
    }

    private async System.Threading.Tasks.Task FetchAndShowSchemaAsync(
        string kind, string objectName, Func<string, System.Threading.Tasks.Task<string>> fetch)
    {
        if (ConnectionString == null) return;

        try
        {
            var content = await fetch(ConnectionString);
            ShowSchemaResult(kind == "Indexes" ? $"Indexes for {objectName}" : $"{kind} {objectName}", content);
        }
        catch (Exception ex)
        {
            ShowSchemaResult($"Error for {objectName}", $"-- Error: {ex.Message}");
        }
    }

    internal void ShowSchemaResult(string title, string content)
    {
        var editor = new AvaloniaEdit.TextEditor
        {
            Text = content,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontSize = 13,
            ShowLineNumbers = true,
            Background = FindBrushResource("BackgroundBrush"),
            Foreground = FindBrushResource("ForegroundBrush"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(4)
        };

        /* SQL syntax highlighting, on the query editor's own lifecycle: installed on attach,
           disposed on detach (#546). An installation owns a tokenization model with its own
           thread, and a thread roots itself against GC — so installing once and never disposing
           leaked a live thread for every schema tab ever closed. Detach also fires on plain tab
           switches, which is why attach re-installs. */
        TextMate.Installation? tm = null;
        editor.AttachedToVisualTree += (_, _) =>
        {
            if (tm != null) return;
            var registryOptions = new TextMateSharp.Grammars.RegistryOptions(TextMateSharp.Grammars.ThemeName.DarkPlus);
            tm = editor.InstallTextMate(registryOptions);
            tm.SetGrammar(registryOptions.GetScopeByLanguageId("sql"));
        };
        editor.DetachedFromVisualTree += (_, _) =>
        {
            tm?.Dispose();
            tm = null;
        };
        SqlColours.KeepOnResize(editor, () => tm);

        // The text area takes the focus, not the editor around it.
        Avalonia.Automation.AutomationProperties.SetName(editor.TextArea, title);

        // Context menu
        var copyItem = new MenuItem { Header = "Copy" };
        copyItem.Click += async (_, _) =>
        {
            var sel = editor.TextArea.Selection;
            if (!sel.IsEmpty)
                await ClipboardHelper.TrySetTextAsync(this, sel.GetText());
        };
        var copyAllItem = new MenuItem { Header = "Copy All" };
        copyAllItem.Click += async (_, _) =>
            await ClipboardHelper.TrySetTextAsync(this, editor.Text);
        var selectAllItem = new MenuItem { Header = "Select All" };
        selectAllItem.Click += (_, _) => editor.SelectAll();
        editor.TextArea.ContextMenu = new ContextMenu
        {
            Items = { copyItem, copyAllItem, new Separator(), selectAllItem }
        };

        // Show in a popup window
        var window = new Window
        {
            Title = title,
            Width = 700,
            Height = 500,
            MinWidth = 400,
            MinHeight = 200,
            Background = FindBrushResource("BackgroundBrush"),
            Foreground = FindBrushResource("ForegroundBrush"),
            Content = editor
        };

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is Window parentWindow)
        {
            window.Icon = parentWindow.Icon;
            window.Show(parentWindow);
        }
        else
        {
            window.Show();
        }
    }

}
