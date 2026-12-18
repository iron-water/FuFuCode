using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Reading;

namespace FuFuCode.Daemon;

/// <summary>
/// 发送、停止与队列。回合不绑任何连接的取消令牌：只随显式停止或宿主退出结束。
/// 立即发送要求会话空闲；插话与后续消息在回合刚结束或已空闲时自动降级为新回合立即发送。
/// </summary>
internal sealed partial class HubSession
{
    private CancellationTokenSource? _inboundAdmission;

    /// <summary>返回时收件已落盘，空闲唤醒已排队。发送者可能占着唯一的槽，不能在此等待准入。</summary>
    internal Task DeliverAsync(KernelInbound input)
    {
        if (Session.Chat is not NativeCSharpChatSession native)
            throw new NotSupportedException("当前会话不支持 inbound。");
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            if (!native.ReceiveInbound(input) || _inboundAdmission is not null) return Task.CompletedTask;
            _turnRevision++;
            _workerPending = true;
            _inboundAdmission = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _ = AdmitInboundAsync(native, _inboundAdmission, _settling, Pin());
        }
        RefreshState();
        return Task.CompletedTask;
    }

    private async Task AdmitInboundAsync(NativeCSharpChatSession native, CancellationTokenSource admission,
        Task settling, IDisposable pin)
    {
        IDisposable? slot = null;
        try
        {
            await Task.Yield();
            await settling.WaitAsync(admission.Token).ConfigureAwait(false);
            while (true)
            {
                lock (_gate)
                {
                    admission.Token.ThrowIfCancellationRequested();
                    if (_closed) return;
                    _workerPending = true;
                    if (_maintenance == 0 && !Session.Coordinator.IsInIdleMaintenance) break;
                }
                await Task.Delay(20, admission.Token).ConfigureAwait(false);
            }
            slot = await _services.Resources.AcquireTurnSlotAsync(admission.Token).ConfigureAwait(false);
            lock (_gate)
            {
                admission.Token.ThrowIfCancellationRequested();
                if (_closed || !native.TryStartInbound()) return;
                ReplaceTurnSlot(slot);
                slot = null;
                _inboundAdmission = null;
            }
        }
        catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
        catch (Exception e) { _services.Log.Write($"inbound wake {Info.Id}: {e.Message}"); }
        finally
        {
            slot?.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_inboundAdmission, admission))
                {
                    _inboundAdmission = null;
                    if (_activity == SessionActivity.Idle && _queue.Count == 0) _workerPending = false;
                }
            }
            admission.Dispose();
            pin.Dispose();
            if (!_lifetime.IsCancellationRequested) RefreshState();
        }
    }

    public async Task SendAsync(string client, HostSendArgs args)
    {
        var images = args.Images ?? [];
        if (string.IsNullOrWhiteSpace(args.Text) && images.Count == 0) throw new ArgumentException("消息不能为空。");
        if (images.Any(image => !ImageFormats.IsNativeModelMime(image.MimeType)))
        {
            (images, var hashes) = NormalizeImages(images, args.ImageHashes);
            args = args with { Images = images, ImageHashes = hashes };
        }
        long? expectedRevision = null;
        (string Model, bool? Declared)? probedImages = null;
        if (images.Count > 0)
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                expectedRevision = _turnRevision;
            }
            probedImages = await ProbeImagesAsync().ConfigureAwait(false);
        }
        // 立即发送要求空闲并占槽；插话/排队在运行中直接挂载，若回合正在收尾或已空闲则自动降级为立即发送。
        IDisposable? acquiredSlot = null;
        var effectiveDelivery = args.Delivery;
        Task submitted;
        Origin origin;
        try
        {
            while (true)
            {
                Task? waitSettling = null;
                var needSlot = false;
                lock (_gate)
                {
                    if (_closed) throw new InvalidOperationException("会话已卸载。");
                    if (args.Delivery == HostDelivery.Immediate)
                    {
                        if (!_settling.IsCompleted)
                        {
                            waitSettling = _settling;
                        }
                        else
                        {
                            RequireIdleLocked();
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) needSlot = true;
                        }
                    }
                    else
                    {
                        if (_activity == SessionActivity.Cancelling)
                            throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
                        if (!_settling.IsCompleted)
                        {
                            waitSettling = _settling;
                        }
                        else if (IsRunningForBusyDeliveryLocked())
                        {
                            effectiveDelivery = args.Delivery;
                        }
                        else if (_inboundAdmission is not null)
                        {
                            throw new InvalidOperationException("会话正在唤醒中，请稍候再发送。");
                        }
                        else
                        {
                            RequireIdleLocked();
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) needSlot = true;
                        }
                    }
                }

                if (waitSettling is not null)
                {
                    acquiredSlot?.Dispose();
                    acquiredSlot = null;
                    await waitSettling.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                    continue;
                }
                if (needSlot)
                {
                    acquiredSlot = await _services.Resources.AcquireTurnSlotAsync(_lifetime.Token).ConfigureAwait(false);
                    continue;
                }

                if (effectiveDelivery == HostDelivery.Immediate)
                {
                    if (_services.Teams?.ReconcileOrphanSuspensions(this) == true) RefreshState();
                    _services.Teams?.PrepareTurn(this);
                }

                var retry = false;
                lock (_gate)
                {
                    if (_closed) throw new InvalidOperationException("会话已卸载。");
                    if (expectedRevision is { } expected &&
                        (_turnRevision != expected || (probedImages is { } p && Session.Chat.CurrentModel != p.Model)))
                        throw new InvalidOperationException("模型或回合已切换；请重新发送。");
                    if (probedImages is { } checkedImages)
                        VerifyImagesAllowed(checkedImages.Model, checkedImages.Declared);

                    if (args.Delivery == HostDelivery.Immediate)
                    {
                        if (!_settling.IsCompleted)
                        {
                            retry = true;
                        }
                        else
                        {
                            RequireIdleLocked();
                            effectiveDelivery = HostDelivery.Immediate;
                        }
                    }
                    else
                    {
                        if (_activity == SessionActivity.Cancelling)
                            throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
                        if (!_settling.IsCompleted)
                        {
                            retry = true;
                        }
                        else if (IsRunningForBusyDeliveryLocked())
                        {
                            effectiveDelivery = args.Delivery;
                        }
                        else if (_inboundAdmission is not null)
                        {
                            throw new InvalidOperationException("会话正在唤醒中，请稍候再发送。");
                        }
                        else
                        {
                            RequireIdleLocked();
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) retry = true;
                        }
                    }

                    if (!retry)
                    {
                        if (effectiveDelivery != HostDelivery.Immediate && acquiredSlot is not null)
                        {
                            acquiredSlot.Dispose();
                            acquiredSlot = null;
                        }
                        var effectiveArgs = effectiveDelivery == args.Delivery
                            ? args
                            : args with { Delivery = effectiveDelivery };
                        _turnRevision++;
                        origin = new(client, effectiveArgs.Text.Trim(), effectiveDelivery);
                        _origins.Add(origin);
                        var wasPending = _workerPending;
                        _workerPending = true;
                        try { submitted = Submit(effectiveArgs, images); }
                        catch
                        {
                            _origins.Remove(origin);
                            _workerPending = wasPending;
                            throw;
                        }
                        if (acquiredSlot is not null)
                        {
                            ReplaceTurnSlot(acquiredSlot);
                            acquiredSlot = null;
                        }
                        break;
                    }
                }
            }
        }
        catch
        {
            acquiredSlot?.Dispose();
            throw;
        }
        try { await submitted.ConfigureAwait(false); }
        catch
        {
            var released = false;
            lock (_gate)
            {
                _origins.Remove(origin);
                if (_activity == SessionActivity.Idle && _queue.Count == 0)
                {
                    _workerPending = false;
                    released = true;
                }
            }
            if (released) ReleaseTurnSlot();
            RefreshState();
            throw;
        }
        // 提交成功可能早于用户消息落盘。立即发送在应答前就要有归属，排队和插话仍以实际开工为准。
        if (effectiveDelivery == HostDelivery.Immediate)
        {
            lock (_gate)
                if (_origins.Any(pending => ReferenceEquals(pending, origin))) _turnOwner = client;
        }
        _services.Teams?.HumanInputAccepted(this);
        try
        {
            var metadata = _services.Manager.Metadata;
            metadata.TouchSession(Info.Id);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { _services.Log.Write($"Touch {Info.Id}: {e.Message}"); }
        Publish(HostProtocol.Frames.Sent, HostProtocol.ToElement(new HostSent(client, args.Text, effectiveDelivery, images.Count)));
        RefreshState();
    }

    /// <summary>
    /// 附件图片里模型不收的格式（BMP、TIFF、HEIC 等）在宿主转成 PNG，超限的顺带缩小；
    /// 原生格式原样不动，保住客户端算好的内容哈希。转过的图没有客户端哈希。
    /// </summary>
    internal static (IReadOnlyList<ChatImage> Images, IReadOnlyList<string?>? Hashes) NormalizeImages(
        IReadOnlyList<ChatImage> images, IReadOnlyList<string?>? hashes)
    {
        var result = images.ToArray();
        var resultHashes = hashes?.ToArray();
        for (var i = 0; i < result.Length; i++)
        {
            if (ImageFormats.IsNativeModelMime(result[i].MimeType)) continue;
            try
            {
                var normalized = FuFuCode.Imaging.ModelImage.Normalize(Convert.FromBase64String(result[i].Data), result[i].MimeType);
                result[i] = new(Convert.ToBase64String(normalized.Bytes), normalized.MimeType);
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or IOException)
            {
                throw new InvalidOperationException($"第 {i + 1} 张图片（{result[i].MimeType}）无法转码：{error.Message}", error);
            }
            if (resultHashes is not null && i < resultHashes.Length) resultHashes[i] = null;
        }
        return (result, resultHashes);
    }

    /// <summary>持锁调用，只做同步校验与提交；返回的任务在锁外等待。</summary>
    private Task Submit(HostSendArgs args, IReadOnlyList<ChatImage> images)
    {
        var chat = Session.Chat;
        var token = CancellationToken.None;
        if (chat is NativeCSharpChatSession native)
        {
            if (args.Delivery == HostDelivery.Immediate && images.Count > 0 && args.ImageHashes is { } hashes)
                return native.SendStructuredAsync(new ChatPromptPayload(args.Text, images,
                    images.Select((image, i) => new ChatInputPart(ChatInputPartKind.Image, Image: image, MimeType: image.MimeType,
                        ContentHash: i < hashes.Count ? hashes[i] : null)).ToArray()), token);
            return (args.Delivery, images.Count > 0) switch
            {
                (HostDelivery.Steer, true) => native.SteerWithImagesAsync(args.Text, images, token),
                (HostDelivery.Steer, false) => native.SteerAsync(args.Text, token),
                (_, true) => native.SendWithImagesAsync(args.Text, images, token),
                _ => native.SendAsync(args.Text, token),
            };
        }
        if (images.Count > 0)
        {
            if (chat is not IChatAttachments attachments || !attachments.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (args.Delivery != HostDelivery.Immediate) throw new NotSupportedException("该后端不支持带图片的插话或排队。");
            return attachments.SendWithImagesAsync(args.Text, images, token);
        }
        return chat.SendAsync(args.Text, token);
    }

    private void RequireIdleLocked()
    {
        if (Session.Coordinator.IsInIdleMaintenance || _maintenance > 0) throw new InvalidOperationException("会话正在进行工作台操作。");
        if (_workerPending || _activity != SessionActivity.Idle || _queue.Count != 0)
            throw new InvalidOperationException("busy");
    }

    private bool IsRunningForBusyDeliveryLocked() =>
        _workerPending && _settling.IsCompleted && _activity != SessionActivity.Cancelling &&
        (_activity is SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying ||
         (_activity == SessionActivity.Idle && _inboundAdmission is null));

    public async Task StopAsync()
    {
        lock (_gate)
        {
            _turnRevision++;
            _inboundAdmission?.Cancel();
        }
        await Session.Coordinator.StopAsync(CancellationToken.None).ConfigureAwait(false);
        Task settling;
        lock (_gate)
        {
            // 停止可能清掉了一条刚提升、还没开工的后续消息：不会再有第二条终态事件，
            // 仍需等工作线程把 Activity 放回 Idle 再宣布空闲。
            if (_settling.IsCompleted && _workerPending && _queue.Count == 0)
                _settling = SettleAsync();
            settling = _settling;
        }
        await settling.ConfigureAwait(false);
        await CancelSuspendedInteractionsAsync().ConfigureAwait(false);
        if (_services.Teams is { } teams)
            await teams.CancelMemberWaitAsync(this).ConfigureAwait(false);
        RefreshState();
    }

    public HostDequeued? DequeueLast()
    {
        if (Session.Chat is not NativeCSharpChatSession native ||
            !native.TryDequeueLast(out var text, out var wasSteering, out var stored))
            return null;
        List<ChatImage>? images = null;
        if (stored is { Count: > 0 })
        {
            images = new(stored.Count);
            foreach (var image in stored)
                if (SessionImageStore.Resolve(image) is { Length: > 0 } data) images.Add(new(data, image.MimeType));
        }
        RefreshState();
        return new(text, wasSteering, images);
    }

    public void AddContextNote(string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        if (Session.Chat is not NativeCSharpChatSession native) throw new NotSupportedException("当前会话不支持上下文备注。");
        native.AddUserContextNote(note);
    }

    /// <summary>重发当前分支最后一条有文字的用户消息；历史不改。</summary>
    public async Task<string> RetryLastAsync(string client)
    {
        if (Session.Chat is not NativeCSharpChatSession native)
            throw new InvalidOperationException("当前会话没有 FUMO 原生发送接口，无法重试。");
        var previous = native.GetHistoryMessages()
            .LastOrDefault(m => m.Role == PureAgentRole.User && !string.IsNullOrWhiteSpace(m.Content))
            ?? throw new InvalidOperationException("当前分支没有可重发的用户文本消息，历史未修改。");
        await SendAsync(client, new HostSendArgs(Info.Id, previous.Content)).ConfigureAwait(false);
        return previous.Content;
    }
}
