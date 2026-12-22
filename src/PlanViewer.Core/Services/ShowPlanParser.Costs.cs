using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

public static partial class ShowPlanParser
{
    private static void ComputeOperatorCosts(
        ParsedPlan plan,
        CancellationToken cancellationToken)
    {
        // EnumerateAll, not batch.Statements: the statements inside a stored procedure's or a
        // function's body are the plan's too, and without this their operators kept a cost of 0
        // and read 0% everywhere (#741).
        foreach (var stmt in PlanStatements.EnumerateAll(plan))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stmt.RootNode == null) continue;
            var totalCost = stmt.StatementSubTreeCost > 0
                ? stmt.StatementSubTreeCost
                : stmt.RootNode.EstimatedTotalSubtreeCost;
            if (totalCost <= 0) totalCost = 1;
            MarkCappedCosts(stmt.RootNode, stmt.StatementSubTreeCost, cancellationToken);
            ComputeNodeCosts(stmt.RootNode, totalCost, cancellationToken);
        }
    }

    /// <summary>
    /// SQL Server never shows an operator's EstimatedTotalSubtreeCost above the statement's
    /// StatementSubTreeCost: it lowers a higher one to the statement cost. A node at the statement
    /// cost that costs MORE than its parent was lowered, so its real cost is unknown and larger.
    /// The parent test keeps the root out (the synthetic statement node has no parent, and the real
    /// root equals its parent), and a node that merely equals its parent is not flagged (#741).
    /// Only StatementSubTreeCost counts: without it there is nothing to compare against.
    /// </summary>
    private static void MarkCappedCosts(
        PlanNode node,
        double statementCost,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = node.Parent;
        node.CostCapped = statementCost > 0
            && parent != null
            && OperatorCostNote.CostsMatch(node.EstimatedTotalSubtreeCost, statementCost)
            && node.EstimatedTotalSubtreeCost > parent.EstimatedTotalSubtreeCost
            && !OperatorCostNote.CostsMatch(node.EstimatedTotalSubtreeCost, parent.EstimatedTotalSubtreeCost);

        foreach (var child in node.Children)
            MarkCappedCosts(child, statementCost, cancellationToken);

        node.CappedChildNodeId = node.Children.FirstOrDefault(c => c.CostCapped)?.NodeId;
    }

    private static void ComputeNodeCosts(
        PlanNode node,
        double totalStatementCost,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var childrenSubtreeCost = node.Children.Sum(c => c.EstimatedTotalSubtreeCost);
        node.EstimatedOperatorCost = FiniteNumber.Clamp(Math.Max(0, node.EstimatedTotalSubtreeCost - childrenSubtreeCost));
        node.CostPercent = (int)Math.Round((node.EstimatedOperatorCost / totalStatementCost) * 100);
        node.CostPercent = Math.Min(100, Math.Max(0, node.CostPercent));
        if (node.OperatorCostUnknown)
        {
            // A capped subtree cost is the statement cost, not the operator's, and its parent
            // subtracts it: neither number is a measurement. 0 keeps them out of IsExpensive,
            // rankings and highlights.
            node.EstimatedOperatorCost = 0;
            node.CostPercent = 0;
        }

        foreach (var child in node.Children)
            ComputeNodeCosts(child, totalStatementCost, cancellationToken);
    }
}
