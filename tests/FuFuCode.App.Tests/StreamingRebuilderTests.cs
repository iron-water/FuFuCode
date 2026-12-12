using FuFuCode.App.Abstractions;
using FuFuCode.App.Streaming;

namespace FuFuCode.App.Tests;

internal static class StreamingRebuilderTests
{
    public static void Run(Checks checks)
    {
        var rebuilder = new MessageRebuilder();
        rebuilder.Apply(new SessionEvent.MessageStarted("m1", MessageRole.Assistant, "fixture-model", 0));
        rebuilder.Apply(new SessionEvent.BlockStarted("m1", 0, MessageBlockKind.Text, null, null));
        rebuilder.Apply(new SessionEvent.TextAppended("m1", 0, "先到"));
        rebuilder.Apply(new SessionEvent.TextAppended("m1", 0, "后到"));
        rebuilder.Apply(new SessionEvent.BlockStarted("m1", 1, MessageBlockKind.ToolCall, "call-1", "read_file"));
        rebuilder.Apply(new SessionEvent.ToolCallAppended("m1", 1, "call-1", """{"path":"a.txt"}"""));
        rebuilder.Apply(new SessionEvent.ToolCallStatusChanged("m1", 1, "call-1", ToolCallStatus.Failed, "error", 5));
        rebuilder.Apply(new SessionEvent.BlockFinished("m1", 1,
            new ToolCallBlock("call-1", "read_file", """{"path":"a.txt"}""", ToolCallStatus.Failed, "error", "boom", true, 5)));
        rebuilder.Apply(new SessionEvent.MessageFinished("m1",
            new ChatMessage("m1", MessageRole.Assistant, "fixture-model",
            [
                new TextBlock("先到后到"),
                new ToolCallBlock("call-1", "read_file", """{"path":"a.txt"}""", ToolCallStatus.Failed, "error", "boom", true, 5),
            ], null, true),
            null));

        var assistant = rebuilder.Timeline.Select(e => e.Message).Where(m => m?.Role == MessageRole.Assistant).Single()!;
        checks.Check(assistant.IsComplete, "MessageRebuilder 消费事件后助手消息收束");
        checks.Equal("先到后到", ((TextBlock)assistant.Blocks[0]).Text, "MessageRebuilder 保留完整聚合文本且无重复");
        var rebuiltTool = assistant.Blocks.OfType<ToolCallBlock>().Single();
        checks.Equal(ToolCallStatus.Failed, rebuiltTool.Status, "MessageRebuilder 保留工具真实失败状态");
        checks.Check(rebuiltTool.IsErrorOutput, "MessageRebuilder 保留 IsErrorOutput");
    }
}
