using BackupToGoogleDrive.Core;

namespace BackupToGoogleDrive.Tests;

public sealed class FolderSelectionTests
{
    // a, a\x, a\x\deep, a\y, b
    private static readonly Dictionary<string, string[]> Tree = new(PathRules.Comparer)
    {
        [""] = ["a", "b"], ["a"] = [@"a\x", @"a\y"], [@"a\x"] = [@"a\x\deep"], [@"a\y"] = [], ["b"] = [], [@"a\x\deep"] = []
    };

    private static FolderSelection Selection(params string[] skipped) => new(skipped, p => Tree[p]);

    [Fact]
    public void UncheckingAFolderTakesEverythingUnderIt()
    {
        var selection = Selection(@"a\x\deep");
        selection.Uncheck("a");
        Assert.Equal(["a"], selection.Skipped);
        Assert.Equal(CheckState.Unchecked, selection.StateOf(@"a\x\deep"));
        Assert.Equal(CheckState.Checked, selection.StateOf("b"));
    }

    [Fact]
    public void AFolderWithSomethingUncheckedBelowIsPartly()
    {
        var selection = Selection(@"a\x");
        Assert.Equal(CheckState.Partly, selection.StateOf("a"));
        Assert.Equal(CheckState.Unchecked, selection.StateOf(@"a\x"));
        Assert.Equal(CheckState.Checked, selection.StateOf(@"a\y"));
        selection.Check("a");
        Assert.Empty(selection.Skipped);
    }

    [Fact]
    public void CheckingOneFolderInsideAnUncheckedOneBringsBackOnlyThatBranch()
    {
        var selection = Selection("a");
        selection.Check(@"a\x\deep");
        // a and a\x come back for the way down; their other subfolders stay out.
        Assert.Equal([@"a\y"], selection.Skipped);
        Assert.Equal(CheckState.Partly, selection.StateOf("a"));
        Assert.Equal(CheckState.Checked, selection.StateOf(@"a\x"));
        Assert.Equal(CheckState.Checked, selection.StateOf(@"a\x\deep"));
    }

    [Fact]
    public void NamesThatStartTheSameAreDifferentFolders()
    {
        var selection = new FolderSelection(["ab"], _ => []);
        Assert.Equal(CheckState.Checked, selection.StateOf("a"));
        Assert.Equal(CheckState.Unchecked, selection.StateOf(@"ab\c"));
    }
}
