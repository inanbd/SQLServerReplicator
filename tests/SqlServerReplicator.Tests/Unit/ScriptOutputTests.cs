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
}
