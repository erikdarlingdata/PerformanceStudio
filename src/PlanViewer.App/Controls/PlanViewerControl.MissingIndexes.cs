using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using PlanViewer.App.Services;
using PlanViewer.Core.Models;
using PlanViewer.Core.Output;
using PlanViewer.Core.Services;

namespace PlanViewer.App.Controls;

public partial class PlanViewerControl : UserControl
{
    private void ShowMissingIndexes(List<MissingIndex> indexes)
    {
        MissingIndexContent.Children.Clear();
        MissingIndexCard.IsVisible = indexes.Count > 0;

        if (indexes.Count > 0)
        {
            MissingIndexHeader.Text = $"Missing Indexes ({indexes.Count})";

            var textBrush = FindBrushResource("ForegroundBrush");
            var impactBrush = FindBrushResource("WarningBrush");

            // Build each missing index row manually (no ItemsControl template binding)
            foreach (var mi in indexes)
            {
                var itemPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };

                var headerRow = new WrapPanel();
                headerRow.Children.Add(new TextBlock
                {
                    Text = mi.FullTableName,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = textBrush,
                    FontSize = 12,
                    // The table is at the end of the name, so a long name wraps and is not cut.
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 12, 0)
                });
                // One child, so that a long table name moves the word and its number down together.
                headerRow.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock { Text = "Impact ", Foreground = textBrush, FontSize = 12 },
                        new TextBlock { Text = $"{mi.Impact:F1}%", Foreground = impactBrush, FontSize = 12 }
                    }
                });
                itemPanel.Children.Add(headerRow);

                if (!string.IsNullOrEmpty(mi.CreateStatement))
                {
                    itemPanel.Children.Add(new SelectableTextBlock
                    {
                        Text = mi.CreateStatement,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 11,
                        Foreground = textBrush,
                        /* Selectable text with no background only hit-tests its glyphs, so a drag
                           that starts in the whitespace between wrapped lines selects nothing. This
                           is the one string in the strip a user actually wants to copy out. */
                        Background = Brushes.Transparent,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(12, 2, 0, 0)
                    });
                }

                MissingIndexContent.Children.Add(itemPanel);
            }
        }
    }

}
