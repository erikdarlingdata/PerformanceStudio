/*
 * Copyright (c) 2026 Erik Darling, Darling Data LLC
 *
 * This file is part of the SQL Server Performance Monitor.
 *
 * Licensed under the MIT License. See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// Finds the statements of an actual plan that another statement in it runs by itself: those of a trigger that fired,
/// and those of the procedure in INSERT ... EXECUTE. A script that has both would do that work twice (#1043).
/// </summary>
internal static class TriggerStatements
{
    internal enum Place
    {
        /// <summary>Nothing shows that another statement ran it.</summary>
        OnItsOwn,
        /// <summary>The object id shows a module that ran as part of a statement that writes, or right after it.</summary>
        InAnother,
        /// <summary>It writes, and nothing shows whether a trigger or an INSERT ... EXECUTE ran it.</summary>
        Unsure,
        /// <summary>It reads inserted or deleted, and nothing shows where its trigger starts and ends.</summary>
        ReadsTriggerTable,
    }

    /// <summary>
    /// The place of each statement, in the order they ran. A trigger's statements come after the one that fired it,
    /// and a procedure's come before their INSERT ... EXECUTE. StatementCompId does not help: a module keeps the numbers
    /// of the batch that first compiled it. Without Query Store there are no object ids either, and dynamic SQL has 0,
    /// the same as the batch. So every write that comes after one that can fire a trigger is at least not sure.
    /// </summary>
    public static Place[] Find(IReadOnlyList<PlanStatementText> statements)
    {
        var places = new Place[statements.Count];
        var ran = new HashSet<string>();
        var leftOut = new HashSet<string>();
        PlanStatementText? before = null;
        var (first, wrote, inside) = (0, false, false);

        for (var i = 0; i < places.Length; i++)
        {
            var statement = statements[i];
            if (!statement.Ran || i == 0 || !statements[i - 1].Ran
                || (statement.StatementId > 0 && statement.StatementId <= statements[i - 1].StatementId))
            {
                ran.Clear();
                leftOut.Clear();
                before = null;
                (first, wrote, inside) = (i, false, false);
            }
            if (!statement.Ran)
                continue;

            if (statement.Type == InsertExec)
                MarkExecuted(statements, places, first, i);

            var isModule = statement.Module is not (null or "0");
            if (isModule && !ran.Contains(statement.Module!)
                && (inside || leftOut.Contains(statement.Module!) || (before != null && CanFire(before))))
            {
                places[i] = Place.InAnother;
                leftOut.Add(statement.Module!);
                inside = true;
                continue;
            }

            if (ReadsTriggerTable(statement.Text))
                places[i] = Place.ReadsTriggerTable;
            else if (wrote && Writes(statement))
                places[i] = Place.Unsure;

            if (statement.Module != null)
                ran.Add(statement.Module);
            wrote |= CanFire(statement);
            before = statement;
            inside = false;
        }

        return places;
    }

    private const string InsertExec = "INSERT EXEC";

    private static bool Writes(PlanStatementText statement) =>
        statement.Type is "INSERT" or "UPDATE" or "DELETE" or "MERGE" or InsertExec;

    /* A temporary table or a table variable has no trigger. */
    private static bool CanFire(PlanStatementText statement) =>
        Writes(statement) && !WritesOnlyTemporary(statement.Text);

    /// <summary>
    /// Whether the text names a temporary table or a table variable as what it writes to. An alias does not show it,
    /// and a second write in parentheses can have another target, so both give false.
    /// </summary>
    internal static bool WritesOnlyTemporary(string text)
    {
        var words = ExternalVariables.Words(text);
        var (depth, target) = (0, -1);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i].ToUpperInvariant();
            if (word is "(" or ")")
                depth += word == "(" ? 1 : -1;
            else if (word is "INSERT" or "UPDATE" or "DELETE" or "MERGE")
            {
                if (depth > 0)
                    return false;
                if (target < 0)
                    target = i + 1;
            }
        }
        if (target < 0)
            return false;

        for (; target < words.Count; target++)
        {
            var word = words[target].ToUpperInvariant();
            if (word is "(" or ")")
                depth += word == "(" ? 1 : -1;
            else if (depth == 0 && word is not ("TOP" or "PERCENT" or "INTO" or "FROM"))
                return word.TrimStart('[', '"') is ['#' or '@', ..];
        }

        return false;
    }

    /* The procedure of an INSERT ... EXECUTE has its statements in front of it. Those that ran as dynamic SQL have the
       object id of the batch, so from there on nothing shows where the procedure starts. */
    private static void MarkExecuted(IReadOnlyList<PlanStatementText> statements, Place[] places, int first, int insert)
    {
        var module = statements[insert].Module;
        var known = module != null;
        for (var i = insert - 1; i >= first; i--)
        {
            var statement = statements[i];
            known = known && statement.Module is not (null or "0") && statement.Module != module;
            if (known)
                places[i] = Place.InAnother;
            else if (places[i] == Place.OnItsOwn && Writes(statement))
                places[i] = Place.Unsure;
        }
    }

    /// <summary>
    /// Whether a FROM list has the table inserted or deleted, which only a trigger can read. A column with that
    /// name, OUTPUT inserted.id, dbo.inserted and a common table expression do not count.
    /// </summary>
    internal static bool ReadsTriggerTable(string text)
    {
        if (!text.Contains("inserted", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("deleted", StringComparison.OrdinalIgnoreCase))
            return false;

        var words = ExternalVariables.Words(text);
        string At(int i) => i >= 0 && i < words.Count ? words[i].ToUpperInvariant() : "";
        static bool IsTriggerTable(string word) => word is "INSERTED" or "DELETED" or "[INSERTED]" or "[DELETED]";

        var expressions = Enumerable.Range(0, words.Count)
            .Where(i => IsTriggerTable(At(i)) && At(i + 1) == "AS" && At(i + 2) == "(")
            .Select(i => At(i).Trim('[', ']')).ToHashSet();

        var lists = new Stack<bool>();
        var inList = false;
        for (var i = 0; i < words.Count; i++)
        {
            var startsTable = At(i - 1) is "FROM" or "JOIN" or "USING" or "," or "(";
            switch (At(i))
            {
                case "FROM" or "USING":
                    inList = true;
                    break;
                case "SELECT" or "WHERE" or "GROUP" or "ORDER" or "HAVING" or "SET" or "VALUES" or "OPTION" or ";":
                    inList = false;
                    break;
                case "(":
                    lists.Push(inList);
                    inList = inList && startsTable;
                    break;
                case ")":
                    inList = lists.TryPop(out var outer) && outer;
                    break;
                case var word when inList && startsTable && IsTriggerTable(word) && At(i + 1) != "."
                    && !expressions.Contains(word.Trim('[', ']')):
                    return true;
            }
        }

        return false;
    }
}
