using SolidworksMcp;

internal static class ToolboxTests
{
    public static void Run()
    {
        var fields = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
            { ["hole"]="0.0135", ["drill"]="#80", ["size"]="#10", ["Pitch"]="24", ["Diameter"]="22" };
        var grid = new Dictionary<string,string> { ["1"]="SI", ["2"]="A", ["60"]="6", ["10"]="12" };
        void Check(string expression, string expected)
        {
            string actual = ToolboxRules.Evaluate(expression, f => fields[f], k => grid[k]);
            if (actual != expected) throw new Exception($"Toolbox expression {expression} returned {actual}");
            Console.WriteLine("PASS Toolbox expression " + expression);
        }
        if (!ToolboxRules.Number("3/16", out var a) || a != 0.1875 ||
            !ToolboxRules.Number("1-1/2", out var b) || b != 1.5 ||
            !ToolboxRules.Number("1 1/2", out var c) || c != 1.5 ||
            ToolboxRules.Number("5/0", out _) || ToolboxRules.Number("3/16 inch", out _) ||
            ToolboxRules.Number("1-4/3", out _) || ToolboxRules.Number("Infinity", out _))
            throw new Exception("Toolbox fractional lengths");
        Console.WriteLine("PASS Toolbox inch and fractional lengths");
        Check("{[HOLE] ([DRILL])}", "0.0135 (#80)");
        Check("{[SIZE]-[pitch]}", "#10-24");
        Check("{<Grid10>}", "12");
        Check("{$IF$<Grid1>=SI:2|1=1:<Grid999>$ENDIF$}", "2");
        Check("{$If$<grid1>=NC:2|1=1:<Grid60>$Endif$}", "6");
        Check("{$IF$<grid2>=A:[Diameter]|1=1:[missing]$ENDIF$}", "22");
        Check("{$IF$<Grid60>-<Grid10>=6-12:RollersDetailed$ENDIF$}", "RollersDetailed");
        Check("{$IF$<Grid60>=1:RollersDetailed$ENDIF$}", "");
        Check("{<Grid1><Grid2>}", "SIA");
        foreach (string invalid in new[] { "{<GridXYZ>}", "{$IF$bad$ENDIF$}", "{$EVAL$1}", "{[foo}" })
        {
            try { Check(invalid, invalid); }
            catch (NotSupportedException) { Console.WriteLine("PASS Toolbox rejected " + invalid); continue; }
            throw new Exception("Toolbox unsupported expression accepted");
        }
    }
}
