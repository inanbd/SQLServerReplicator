using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class ScriptOutputTests
{
    private static ReplicationScript ScriptWithSecret(out ScriptStep step)
    {
        step = StepFactory.Exec(TestData.Target("SQL01"), "Sales", "Create agent",
            new ProcCall("sys.sp_addlogreader_agent").Arg("job_login", @"CORP\svc").Secret("job_password", "Sup3r$ecret", "Password for CORP\\svc"));
        return new ReplicationScript("Test", [step, step]);
    }

    [Fact]
    public void Display_text_masks_secrets()
    {
        var text = ScriptWithSecret(out _).ToDisplayText();

        Assert.DoesNotContain("Sup3r$ecret", text);
        Assert.Contains("@job_password = N'********'", text);
        Assert.Contains("-- Server: SQL01 (SQL01), database: Sales", text);
    }

    [Fact]
    public void Sqlcmd_script_uses_variables_and_connects_to_each_server()
    {
        var text = ScriptWithSecret(out _).ToSqlCmdScript();

        Assert.DoesNotContain("Sup3r$ecret", text);
        Assert.Contains(":setvar SECRET_1 \"\"", text);
        Assert.Contains("@job_password = N'$(SECRET_1)'", text);
        Assert.Contains(":CONNECT SQL01", text);
        Assert.Contains("USE [Sales];", text);

        // The same secret is declared once.
        Assert.Single(text.Split('\n'), l => l.StartsWith(":setvar", StringComparison.Ordinal));
    }

    [Fact]
    public void Sqlcmd_script_says_how_to_write_quotes_in_a_password()
    {
        var text = ScriptWithSecret(out _).ToSqlCmdScript();

        var hint = text.IndexOf("-- Write ' as '' and \" as \"\" inside a value", StringComparison.Ordinal);
        Assert.True(hint > 0 && hint < text.IndexOf(":setvar SECRET_1", StringComparison.Ordinal));
    }

    [Fact]
    public void Line_breaks_in_names_do_not_end_a_comment()
    {
        var step = StepFactory.Exec(TestData.Target("SQL01\nDROP TABLE a;"), "Sales", "Add\r\nDROP TABLE b;",
            new ProcCall("sys.sp_x").Secret("job_password", "pw", "Password\nDROP TABLE c;"));
        var script = new ReplicationScript("Title\nDROP TABLE d;", [step]);

        foreach (var text in new[] { script.ToDisplayText(), script.ToSqlCmdScript() })
        {
            Assert.DoesNotContain(text.Split('\n'), line => line.StartsWith("DROP", StringComparison.Ordinal));
            Assert.Contains("-- Title DROP TABLE d;", text);
            Assert.Contains("-- Step 1: Add DROP TABLE b;", text);
        }
    }

    [Fact]
    public void Sqlcmd_script_changes_database_before_errors_are_ignored()
    {
        var script = new ReplicationScript("Test", [StepFactory.Sql(TestData.Target(), "Sales", "Optional", "DROP TABLE dbo.Old;", continueOnError: true)]);

        var text = script.ToSqlCmdScript().ReplaceLineEndings("\n");

        // When USE fails, the script stops; the step never runs in the database that happens to be open.
        Assert.Contains("USE [Sales];\nSET QUOTED_IDENTIFIER ON;\nGO\n:on error ignore\nDROP TABLE dbo.Old;\nGO\n:on error exit\n", text);
    }

    [Theory]
    [InlineData("shop.database.windows.net", true)]
    [InlineData("tcp:shop.database.windows.net,1433", true)]
    [InlineData("shop.database.chinacloudapi.cn", true)]
    [InlineData("shop.a1b2c3d4.database.windows.net", false)]
    [InlineData("SQL01", false)]
    public void Sqlcmd_script_explains_azure_sql_database(string address, bool isAzureSqlDatabase)
    {
        var azure = TestData.Target() with { Address = address };
        var script = new ReplicationScript("Test",
        [
            StepFactory.Sql(azure, "master", "Login", "SELECT 1;"),
            StepFactory.Sql(azure, "Sales", "Table", "SELECT 2;"),
            StepFactory.Sql(azure, "Sales", "Another table", "SELECT 3;"),
            StepFactory.Sql(TestData.Target("SQL02"), "Orders", "Not in Azure", "SELECT 4;"),
        ]);

        var text = script.ToSqlCmdScript().ReplaceLineEndings("\n");

        Assert.Equal(isAzureSqlDatabase, text.Contains("Azure SQL Database can't switch to another database with USE"));
        if (isAzureSqlDatabase)
        {
            var server = ServerAddress.WithoutPort(address);
            Assert.Contains($"--   {server}: master\n--   {server}: Sales\n-- With sqlcmd.exe, name the database with -d.", text);
            Assert.DoesNotContain("SQL02: Orders", text);
        }
    }

    [Fact]
    public void Sqlcmd_script_ignores_errors_only_for_optional_steps()
    {
        var script = new ReplicationScript("Test",
        [
            StepFactory.Sql(TestData.Target(), "master", "Optional", "SELECT 1;", continueOnError: true),
            StepFactory.Sql(TestData.Target(), "master", "Required", "SELECT 2;"),
        ]);

        var text = script.ToSqlCmdScript();

        var ignore = text.IndexOf(":on error ignore", StringComparison.Ordinal);
        var optional = text.IndexOf("SELECT 1;", StringComparison.Ordinal);
        var exit = text.LastIndexOf(":on error exit", StringComparison.Ordinal);
        var required = text.IndexOf("SELECT 2;", StringComparison.Ordinal);
        Assert.True(ignore < optional && optional < exit && exit < required);
    }

    [Fact]
    public void Secret_parameter_names_are_unique_across_steps()
    {
        var a = DistributionScriptBuilder.CreateMasterKeyStep(TestData.Target(), "db1");
        var b = DistributionScriptBuilder.CreateMasterKeyStep(TestData.Target(), "db2");

        Assert.NotEqual(a.Secrets[0].ParameterName, b.Secrets[0].ParameterName);
    }

    [Fact]
    public void Secret_to_string_never_reveals_the_value()
    {
        var secret = new ScriptSecret("@p", "value123", "label");

        Assert.DoesNotContain("value123", secret.ToString());
    }

    [Fact]
    public void Null_secret_is_written_as_null()
    {
        var step = StepFactory.Exec(TestData.Target(), "db", "x", new ProcCall("sp_x").Secret("job_password", null, "unused"));

        Assert.Contains("@job_password = NULL", step.Sql);
        Assert.Empty(step.Secrets);
    }

    [Fact]
    public void Servers_lists_each_target_once()
    {
        var a = TestData.Target("A");
        var b = TestData.Target("B");
        var script = new ReplicationScript("x",
        [
            StepFactory.Sql(a, "master", "1", "SELECT 1"),
            StepFactory.Sql(b, "master", "2", "SELECT 2"),
            StepFactory.Sql(a, "master", "3", "SELECT 3"),
        ]);

        Assert.Equal([a, b], script.Servers);
    }

    [Fact]
    public void Clean_up_steps_are_labelled_and_explained_in_sqlcmd_scripts()
    {
        var script = new ReplicationScript("With clean-up",
        [
            StepFactory.Sql(TestData.Target(), "Sales", "Do the work", "SELECT 1;"),
            StepFactory.Sql(TestData.Target(), "Sales", "Start the agent again", "SELECT 2;") with { AlwaysRun = true },
        ]);

        var text = script.ToSqlCmdScript();

        Assert.Contains("run the steps marked \"Clean-up\" yourself", text);
        Assert.Contains("-- Step 2: Clean-up: Start the agent again", text);
        Assert.True(text.IndexOf(":on error ignore", StringComparison.Ordinal) > text.IndexOf("-- Step 2", StringComparison.Ordinal));
    }

    [Fact]
    public void Sqlcmd_script_keeps_a_dollar_sign_before_a_parenthesis_as_it_is()
    {
        // sqlcmd replaces $(name) in quoted names, strings and comments too, and stops when it doesn't know the variable.
        var step = StepFactory.Exec(TestData.Target(), "Costs $(eur)", "Filter Price $(x)",
            new ProcCall("sys.sp_x").Arg("column", "Price $(x)").Secret("job_password", "pw", "Password"));

        var text = new ReplicationScript("Test", [step]).ToSqlCmdScript();

        Assert.Contains(":setvar DOLLAR \"$\"", text);
        Assert.Contains("Price $(DOLLAR)(x)", text);
        Assert.Contains("USE [Costs $(DOLLAR)(eur)];", text);
        Assert.Contains("-- Step 1: Filter Price $(DOLLAR)(x)", text);
        Assert.Contains("@job_password = N'$(SECRET_1)'", text);
        Assert.DoesNotContain("$(x)", text);

        // The title comes first in the file, so the variable has to come before it.
        var titled = new ReplicationScript("Publish $(eur)", [step]).ToSqlCmdScript();
        Assert.Contains("-- Publish $(DOLLAR)(eur)", titled);
        Assert.True(titled.IndexOf(":setvar DOLLAR", StringComparison.Ordinal) < titled.IndexOf("-- Publish", StringComparison.Ordinal));

        // Scripts that don't need it aren't cluttered with it.
        Assert.DoesNotContain("DOLLAR", ScriptWithSecret(out _).ToSqlCmdScript());
    }
}
