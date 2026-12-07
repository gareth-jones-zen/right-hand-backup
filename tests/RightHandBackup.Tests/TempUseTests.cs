namespace RightHandBackup.Tests;

/// <summary>Every folder a test makes comes from the shared TestTemp, which removes the run's folder at the end.</summary>
public class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
}
