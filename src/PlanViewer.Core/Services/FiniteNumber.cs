namespace PlanViewer.Core.Services;

/// <summary>
/// Every number in a plan file is finite, but a difference, a sum, a product or a quotient of two of
/// them may not be, and JSON can write neither infinity nor NaN. The parser, the result mapper and
/// <see cref="RowEstimateHelper"/> pass such a number through here.
/// </summary>
internal static class FiniteNumber
{
    /// <summary>
    /// Infinity stops at the largest number there is, or the smallest, and NaN is 0. An overflowed
    /// cost still ranks above every cost that did not overflow. Two that both overflowed are the same
    /// number, so a ranking keeps them in statement order.
    /// </summary>
    public static double Clamp(double value) =>
        double.IsNaN(value) ? 0 : Math.Clamp(value, double.MinValue, double.MaxValue);
}
