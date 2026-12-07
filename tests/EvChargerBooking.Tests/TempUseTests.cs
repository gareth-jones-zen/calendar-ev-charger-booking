namespace EvChargerBooking.Tests;

/// <summary>Every folder and file the tests make comes from TestTemp (background-tools-lib, tests/Shared/TestTemp.cs):
/// nothing here, nor in tests/Shared (compiled into this project), asks the system for its temp folder.</summary>
public class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is()
    {
        TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
        TestTemp.AssertNoDirectTempUse(Path.GetFullPath(Path.Combine(TestTemp.ProjectFolder, "..", "Shared")));
    }
}
