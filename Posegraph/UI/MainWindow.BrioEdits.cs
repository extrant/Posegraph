using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Posegraph.Backend;
using Posegraph.Library;

namespace Posegraph.UI;

/// <summary>
/// 用户应用姿势后又在 Brio 里手动改了骨骼：隔几秒看 Brio 对这些骨骼的增量有没有变，变了再和套好时读回的基准比，有差别就提示「收进修正」。
/// 收进来 = 后端把改动换成调整页的关节偏移（和 3D 页拖骨骼是同一套），再按图存进图库的修正：
/// 下次打开这张图自动套上，改别的调整值重新应用时也不会把 Brio 里的改动冲掉。
/// 只比身体骨骼的朝向（脸部骨骼、位置、缩放不比）；辅助骨跟着主骨联动，单独改辅助骨收不进来。
/// </summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan BrioEditPollInterval = TimeSpan.FromSeconds(2);

    // 最近一次推送到角色的姿势，以及当时的参数、参考姿势、角色和会话（比较、换算都以它为准）。
    // Base：套好后读回的基准（刚套完、还没读到时 null）。Who：合并会话里是哪个人（单人会话为 null）。Actor 是下拉框选的（null 是「GPose 目标」），Index、Race 是实际套到的那个角色：之后切换目标也还认得是谁
    private sealed record Pushed(string Pose, RetargetParams Params, string? Reference, bool Trust, int? Actor, int Index, string? Race,
                                 string Sid, int Person, string? Sha1, IReadOnlySet<string> Bones, DateTime At, string Preset,
                                 MergePerson? Who = null, PoseApplier.PoseReading? Base = null)
    {
        /// <summary>读回的姿势换算成「从推送的姿势改起」：扣掉游戏自己转头等本来就有的差。</summary>
        public string Edited(string now) => Base is { } b ? PoseDiff.Rebase(now, b.Pose, Pose) : now;
    }

    private Pushed? _pushed;
    private DateTime _brioPolledAt;
    private volatile bool _brioPolling;
    private PoseApplier.PoseReading? _brioEdited;   // 读回的、在 Brio 里改过的姿势
    private int _brioEditCount;
    private bool _brioAbsorbing;

    /// <summary>推送成功后记下这份姿势（PushAsync 调用）。</summary>
    private void RememberPushed(string pose, int index)
    {
        if (_session is not { } session) return;
        var trust = _referenceSignature is { } sig && _cleanSignatures.Contains(sig);
        var bones = (PoseApplier.BoneNames(pose) ?? []).Where(PoseDiff.Counts).ToHashSet();
        var pushed = new Pushed(pose, _params.Clone(), _reference, trust, _actor, index, _raceOverride ?? _detectedRace, session.SessionId, _person,
                                _imageSha1, bones, DateTime.UtcNow, _preset, CurrentPerson);
        _pushed = pushed;
        _brioEdited = null;
        _brioEditCount = 0;
        _ = Task.Run(async () =>
        {
            try
            {
                // 这么快就进了姿势编辑器：读到的可能已经是改过的，不能当基准
                if (await _applier.ReadAsync(index, bones, settle: true) is { } reading && !PoseEditing)
                    Interlocked.CompareExchange(ref _pushed, pushed with { Base = reading }, pushed);
            }
            catch
            {
                // 读不到就没有基准，退回和推送的姿势比
            }
        });
    }

    /// <summary>角色身上已经不是当前图推送的姿势了（还原、别的页面套了别的姿势、退出 GPose）：不再比较。</summary>
    private void ForgetPushed()
    {
        _pushed = null;
        _brioEdited = null;
        _brioEditCount = 0;
    }

    /// <summary>任何地方给角色套好了姿势（主窗口自己推送的，随后会由 RememberPushed 重新记下）。</summary>
    private void OnPoseApplied(PoseApplier.AppliedPose applied)
    {
        if (_pushed?.Index == applied.Index) ForgetPushed();
    }

    /// <summary>推送的还是现在选的角色、开着的图和人：换了以后不提示、也不能收（会收进别的图）。</summary>
    private bool IsCurrent(Pushed pushed) => pushed.Actor == _actor && pushed.Sid == _session?.SessionId && pushed.Person == _person;

    /// <summary>每帧调用：在 GPose 里、推送过当前图当前人的姿势时，隔一会读回角色姿势比一比。</summary>
    private void PollBrioEdits()
    {
        if (_pushed is not { } pushed || _brioPolling || _brioAbsorbing || _rtBusy || !_clientState.IsGPosing || PoseEditing) return;
        if (!IsCurrent(pushed) || (pushed.Base is null && DateTime.UtcNow - pushed.At < BrioEditPollInterval)) return;
        if (DateTime.UtcNow - _brioPolledAt < BrioEditPollInterval) return;
        _brioPolledAt = DateTime.UtcNow;
        _brioPolling = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var now = await _applier.ReadAsync(pushed.Index, pushed.Bones);
                if (now is null || !ReferenceEquals(_pushed, pushed)) return;
                var count = 0;
                if (now.Stacks is { } stacks && stacks == pushed.Base?.Stacks)
                    // Brio 里没动过：有差也是游戏自己转头、动画在播，基准跟着换成现在的
                    Interlocked.CompareExchange(ref _pushed, pushed with { Base = now }, pushed);
                else if (now.Stacks != "")   // 空的 = 在 Brio 里重置了姿势，不是改骨骼
                {
                    count = PoseDiff.CountEdits(pushed.Base?.Pose ?? pushed.Pose, now.Pose, pushed.Bones);
                    // 基准没读到增量（当时 Brio 还有导入没执行完）：姿势没差就补上
                    if (count == 0 && now.Stacks is not null && pushed.Base?.Stacks is null)
                        Interlocked.CompareExchange(ref _pushed, pushed with { Base = now }, pushed);
                }
                _brioEdited = count > 0 ? now : null;
                _brioEditCount = count;
            }
            catch
            {
                // 读不到就下次再试（角色切换、退出 GPose 时常见）
            }
            finally
            {
                _brioPolling = false;
            }
        });
    }

    /// <summary>主窗口工具栏下面的提示条：Brio 里改了几根骨骼，「收进修正」/「忽略」。</summary>
    private void DrawBrioEditsBanner()
    {
        if (_brioEditCount <= 0 || _brioEdited is not { } edited || _pushed is not { } pushed || !IsCurrent(pushed)) return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Yellow, Loc.F("检测到在 Brio 里改了 {0} 根骨骼", _brioEditCount));
        ImGui.SameLine();
        using (ImRaii.Disabled(_brioAbsorbing))
            if (ImGui.SmallButton(Loc.T("收进修正并存进图库")))
                AbsorbBrioEdits();
        ItemTip(Loc.T("把 Brio 里的改动存进这张图（变成 3D 页的关节偏移），下次打开自动套上。\n只收身体骨骼的朝向"));
        ImGui.SameLine();
        if (ImGui.SmallButton(Loc.T("忽略")))
        {
            // 以现在的姿势为准，之后再改才提示
            _editorEdited = false;
            _pushed = pushed with { Pose = pushed.Edited(edited.Pose), Base = edited };
            _brioEdited = null;
            _brioEditCount = 0;
        }
    }

    private volatile bool _editorEdited;   // 姿势编辑器点了「完成」、改动还没收进修正也没忽略
    private Pushed? _editorFailed;         // 上次没存成的是哪一次推送的姿势（换图前再试一次；已经套了别的姿势就算了）

    /// <summary>
    /// 姿势编辑器点「完成」时，以及编辑中 / 编辑完还没存就换图时调用：结束编辑，把角色身上的改动存进这张图的修正——
    /// 骨骼朝向换成关节偏移、整个人挪的位置加到整体位移、拖过的视线存成眼球相对头部的朝向。
    /// 换图时这一步在新图打开之前做（会话、参数都还是这张图的），不然新图的姿势一套上，改动就丢了。失败不挡换图，只提示。
    /// </summary>
    private async Task SaveEditorEditsAsync()
    {
        var editing = PoseEditing;
        if (!editing && !_editorEdited) return;
        if (editing) PoseEditor?.Finish();
        _editorEdited = false;
        var failed = Interlocked.Exchange(ref _editorFailed, null);
        if (!editing && failed is not null && (_pushed is not { } same || same.At != failed.At)) return;
        var gaze = PoseEditor?.Gaze();
        if (_pushed is not { } pushed || pushed.Sha1 is not { } sha1)
        {
            SetStatus(Loc.T("这个姿势不是从当前图应用的，改动只留在角色身上，没存进图库"), Yellow);
            return;
        }
        _brioAbsorbing = true;
        try
        {
            await Task.Delay(400);   // 等编辑器最后一下写进游戏
            if (await _applier.ReadAsync(pushed.Index, pushed.Bones) is not { } now)
            {
                RetryEditorLater(pushed, Loc.T("读不到角色的姿势"));
                return;
            }
            var edited = pushed.Edited(now.Pose);
            var r = await _client.BrioEditsAsync(pushed.Sid, pushed.Person, pushed.Params, pushed.Reference, pushed.Race,
                                                 pushed.Trust, _useAux, edited);
            var moved = r.RootOffset is { Length: 3 } offset && !offset.SequenceEqual(pushed.Params.RootOffset);
            if (r.Changed.Length == 0 && !moved && gaze is null)
            {
                Interlocked.CompareExchange(ref _pushed, pushed with { Pose = edited, Base = now }, pushed);
                SetStatus(Loc.T("姿势编辑器里没有可存的改动"), Yellow);
                return;
            }
            var current = StoreEdit(pushed, sha1, r, moved, gaze);
            if (current) _pushed = pushed with { Pose = edited, Base = now, Params = _params.Clone() };
            _brioEdited = null;
            _brioEditCount = 0;
            var what = EditParts(r, moved, gaze);
            SetStatus(current ? Loc.F("已把姿势编辑器的改动（{0}）存进这张图的修正", what)
                      : pushed.Who is not null && sha1 == _imageSha1 ? Loc.F("已把姿势编辑器的改动（{0}）存进编辑的那个人的修正", what)
                      : Loc.F("已把姿势编辑器的改动（{0}）存进上一张图的修正", what), Green);
        }
        catch (Exception ex)
        {
            RetryEditorLater(pushed, ex.Message);
        }
        finally
        {
            _brioAbsorbing = false;
        }
    }

    private void RetryEditorLater(Pushed pushed, string why)
    {
        // 上面可能已经把基准换过：以现在记着的为准
        _editorFailed = _pushed is { } now && now.At == pushed.At ? now : pushed;
        _editorEdited = true;
        SetError(Loc.F("姿势编辑器的改动没能存进图库：{0}", why) + Loc.T("。改动还在角色身上，换图前会再存一次"));
    }

    /// <summary>
    /// 编辑结果写进这张图的修正（合并会话里只写进编辑的那个人的）；正开着这张图、这个人时，3D 页、调整页跟着更新（不重新推送）。
    /// 返回是不是现在开着的图和人。
    /// </summary>
    private bool StoreEdit(Pushed pushed, string sha1, BrioEditsResult r, bool moved, Dictionary<string, float[]>? gaze)
    {
        var current = sha1 == _imageSha1 && pushed.Who == CurrentPerson;
        var p = current ? _params : pushed.Params.Clone();
        p.Offsets = new Dictionary<string, float[]>(r.Offsets);
        if (moved) p.RootOffset = (float[])r.RootOffset!.Clone();
        if (gaze is not null) p.Gaze = gaze.ToDictionary(kv => kv.Key, kv => (float[])kv.Value.Clone());
        StoreFix(sha1, pushed.Who, current ? _preset : pushed.Preset, p);
        if (!current) return false;
        _savedFix = FullSnapshot(_preset, _params);
        RequestRetarget(false);
        return true;
    }

    /// <summary>
    /// 把一份修正存进图库：who 为 null 是单人模式，存成这张图的；合并会话里只存这个人的，不碰别人和单人模式那份。
    /// </summary>
    private void StoreFix(string sha1, MergePerson? who, string preset, RetargetParams p)
    {
        var fix = new SavedCorrection(preset, p.Clone(), DateTime.Now);
        if (who is null)
        {
            Library.WriteCorrection(sha1, fix);
            return;
        }
        (who.Saved, who.Params, who.Preset) = (fix, p.Clone(), preset);
        if (_paint is { } paint && paint.Sha1 == sha1)
        {
            if (paint.People.Contains(who)) WritePeople(paint);
        }
        else if (Library.ReadPeople(sha1) is { } stored && who.Slot >= 0 && who.Slot < stored.People.Length)
        {
            stored.People[who.Slot] = fix;   // 已经换到别的图了：直接改那张图存的那份
            Library.WritePeople(sha1, stored);
        }
    }

    /// <summary>「保存修正」：单人模式存这张图的；合并会话里把每个人没存的调整各存各的。</summary>
    private void SaveFix(string sha1)
    {
        StoreFix(sha1, CurrentPerson, _preset, _params);
        if (_mergeSession)
            foreach (var p in People.Where(IsUnsaved).ToList())
                StoreFix(sha1, p, p.Preset ?? _mergePreset, p.Params!);
        _savedFix = FullSnapshot(_preset, _params);
    }

    private static string EditParts(BrioEditsResult r, bool moved, Dictionary<string, float[]>? gaze)
    {
        var parts = new List<string>();
        if (r.Changed.Length > 0) parts.Add(Loc.F("{0} 根骨骼的朝向", r.Changed.Length));
        if (moved) parts.Add(Loc.T("整体位置"));
        if (gaze is not null) parts.Add(Loc.T("视线"));
        return string.Join(Loc.T("、"), parts);
    }

    /// <summary>编辑到一半退出了 GPose（没点「完成」）：把最后的姿势存进图库里的修正，下次打开这张图就有。</summary>
    private void SaveLeftEdit(Pushed? from, string left, Dictionary<string, float[]>? gaze)
    {
        if (from is not { } pushed || pushed.Sha1 is not { } sha1)
        {
            SetStatus(Loc.T("退出 GPose 时还在编辑：这个姿势不是从当前图应用的，改动没有保存"), Yellow);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var r = await _client.BrioEditsAsync(pushed.Sid, pushed.Person, pushed.Params, pushed.Reference, pushed.Race,
                                                     pushed.Trust, _useAux, pushed.Edited(left));
                var moved = r.RootOffset is { Length: 3 } offset && !offset.SequenceEqual(pushed.Params.RootOffset);
                if (r.Changed.Length == 0 && !moved && gaze is null) return;
                StoreEdit(pushed, sha1, r, moved, gaze);
                SetStatus(Loc.F("退出 GPose 时还在编辑：改动（{0}）已经存进这张图的修正", EditParts(r, moved, gaze)), Green);
            }
            catch (Exception ex)
            {
                SetError(Loc.F("退出 GPose 时还在编辑，改动没能存进图库：{0}", ex.Message));
            }
        });
    }

    private void AbsorbBrioEdits()
    {
        _editorEdited = false;
        if (_pushed is not { } pushed || _brioEdited is not { } now || !IsCurrent(pushed)) return;
        var edited = pushed.Edited(now.Pose);
        _brioAbsorbing = true;
        SetStatus(Loc.T("正在把 Brio 里的改动收进修正…"), Yellow);
        _ = Run(async () =>
        {
            try
            {
                var r = await _client.BrioEditsAsync(pushed.Sid, pushed.Person, pushed.Params, pushed.Reference, pushed.Race,
                                                     pushed.Trust, _useAux, edited);
                if (!IsCurrent(pushed))
                {
                    SetStatus(Loc.T("已经换了图或角色，Brio 里的改动没有收进修正"), Yellow);
                    return;
                }
                if (r.Changed.Length == 0)
                {
                    SetStatus(Loc.T("Brio 里改的是辅助骨、脸部或骨骼位置，收不进修正（已忽略）"), Yellow);
                }
                else
                {
                    _params.Offsets = new Dictionary<string, float[]>(r.Offsets);
                    var saved = "";
                    if (pushed.Sha1 is { } sha1 && sha1 == _imageSha1)
                    {
                        StoreFix(sha1, pushed.Who, _preset, _params);
                        _savedFix = FullSnapshot(_preset, _params);
                        saved = Loc.T("，已存进图库");
                    }
                    SetStatus(Loc.F("已把 Brio 里 {0} 根骨骼的改动收进修正", r.Changed.Length) + saved
                              + (r.ResidualDeg > 3 ? Loc.F("（还差 {0:0}°：部分改动是辅助骨或位置）", r.ResidualDeg) : ""), Green);
                    RequestRetarget(false);
                }
                _pushed = pushed with { Pose = edited, Base = now, Params = _params.Clone() };
                _brioEdited = null;
                _brioEditCount = 0;
            }
            catch (Exception ex)
            {
                SetError(Loc.F("收进修正失败：{0}", ex.Message));
            }
            finally
            {
                _brioAbsorbing = false;
            }
        });
    }
}
