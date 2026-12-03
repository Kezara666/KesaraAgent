using Agent.Core.Agent;
using Xunit;

namespace Agent.Core.Tests.Agent;

public sealed class TodoListTests
{
    [Fact]
    public void FR113ListIsReplacedAndRenderedWithStates()
    {
        var todo = new TodoList();

        todo.Update("- [x] read the file\n- [>] fix the bug\n- [ ] run the tests");
        var shown = todo.Update("1. [x] read the file\n2. [x] fix the bug\n3. [ ] run the tests");

        Assert.Equal("Todo (2 of 3 done):\n- [x] read the file\n- [x] fix the bug\n- [ ] run the tests", shown);
    }

    [Fact]
    public void FR113PlainLinesBecomeOpenItemsAndNoItemsShowsTheList()
    {
        var todo = new TodoList();
        todo.Update("- write the plan\n* check it");

        Assert.Equal("Todo (0 of 2 done):\n- [ ] write the plan\n- [ ] check it", todo.Update(null));
    }
}
