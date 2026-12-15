using System.Text.Json;

namespace FuFuCode.Core;

/// <summary>原生会话与远程宿主共享的命令应答，不依赖具体传输方式。</summary>
public sealed record RpcResponse(string Id, string Command, bool Success, JsonElement? Data, string? Error);

/// <summary>命令失败或历史记录格式不符合预期。</summary>
public sealed class RpcException(string message, Exception? inner = null) : Exception(message, inner);
