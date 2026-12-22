using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;

namespace PlanViewer.Core.Tests;

public class HeadlessUiSharedObjectTests
{
    /// <summary>
    /// The class constructors are asked for on this test's own thread first, as a plain test that
    /// calls a control's static method does. The brushes must still belong to the UI thread.
    /// </summary>
    [Fact]
    public void TheAppsSharedBrushesBelongToTheUiThreadWhicheverTestUsesThemFirst()
    {
        var fields = HeadlessUi.SharedObjectFields().ToList();
        foreach (var type in fields.Select(field => field.DeclaringType!).Distinct())
        {
            RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        }

        HeadlessUi.Run(() =>
        {
            var objects = fields
                .Select(field => (Name: $"{field.DeclaringType!.Name}.{field.Name}", Value: field.GetValue(null) as AvaloniaObject))
                .Where(entry => entry.Value is not null)
                .ToList();

            Assert.Contains(objects, entry => entry.Name == "PlanViewerControl.EdgeBrush");
            Assert.Empty(objects.Where(entry => !entry.Value!.CheckAccess()).Select(entry => entry.Name));
        });
    }
}
