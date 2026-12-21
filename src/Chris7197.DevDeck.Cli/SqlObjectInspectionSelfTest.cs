using chris7197.DevDeck.Core;

internal static class SqlObjectInspectionSelfTest
{
    public static int Run(DevDeckRuntime runtime)
    {
        int failures = 0;
        void Check(string name, bool passed)
        {
            Console.WriteLine($"{name}: {(passed ? "PASS" : "FAIL")}");
            if (!passed) failures++;
        }

        Check("Script action registration", runtime.FindAction(SqlObjectInspectionOperation.ScriptActionId) is SqlObjectInspectionOperation);
        Check("Dependencies action registration", runtime.FindAction(SqlObjectInspectionOperation.DependenciesActionId) is SqlObjectInspectionOperation);
        Check("Unqualified", SqlObjectReference.FromSelection("vwTest") == new SqlObjectReference(null, "vwTest"));
        Check("Qualified", SqlObjectReference.FromSelection("MRP.PlanningActions") == new SqlObjectReference("MRP", "PlanningActions"));
        Check("Whitespace around dot", SqlObjectReference.FromSelection(" [MRP] . [PlanningActions] ") == new SqlObjectReference("MRP", "PlanningActions"));
        Check("Escaped bracket", SqlObjectReference.FromSelection("[My Schema].[a]]b]") == new SqlObjectReference("My Schema", "a]b"));
        Check("Double quotes", SqlObjectReference.FromSelection("\"MRP\".\"My View\"") == new SqlObjectReference("MRP", "My View"));
        Check("Reject SQL statement", SqlObjectReference.FromSelection("MRP.x; DROP TABLE t") is null);
        Check("Reject three-part name", SqlObjectReference.FromSelection("db.MRP.x") is null);
        Check("Reject string literal", SqlObjectReference.FromSelection("'MRP.x'") is null);
        Check("Reject temporary object", SqlObjectReference.FromSelection("#temp") is null);
        Check("Reject variable", SqlObjectReference.FromSelection("@var") is null);
        Check("Reject comment", SqlObjectReference.FromSelection("--MRP.x") is null);

        const string sql = "SELECT *\r\nFROM [MRP].[PlanningActions];";
        SqlObjectReference expected = new("MRP", "PlanningActions");
        Check("Caret on schema", SqlObjectReference.AtCaret(sql, sql.IndexOf("MRP", StringComparison.Ordinal) + 1) == expected);
        Check("Caret on name", SqlObjectReference.AtCaret(sql, sql.IndexOf("PlanningActions", StringComparison.Ordinal) + 4) == expected);
        Check("Caret on dot", SqlObjectReference.AtCaret(sql, sql.IndexOf('.') ) == expected);
        Check("Caret at end", SqlObjectReference.AtCaret(sql, sql.IndexOf(';')) == expected);
        Check("CRLF caret position", SqlObjectReference.OffsetFromLineColumn(sql, 2, 7) == sql.IndexOf("[MRP]", StringComparison.Ordinal) + 1);
        Check("Reject blank line", SqlObjectReference.OffsetFromLineColumn(sql, 3, 1) == -1);
        Check("Reject cross-database caret", SqlObjectReference.AtCaret("EXEC db.MRP.x", 12) is null);
        Check("Ignore comment under caret", SqlObjectReference.AtCaret("-- MRP.x", 6) is null);
        Check("Ignore string under caret", SqlObjectReference.AtCaret("SELECT 'MRP.x'", 10) is null);
        Console.WriteLine(failures == 0 ? "SQL inspection self-test: PASS" : $"SQL inspection self-test: {failures} failed");
        return failures == 0 ? 0 : 1;
    }
}
