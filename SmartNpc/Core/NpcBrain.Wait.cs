namespace SmartNpc.Core;

public sealed unsafe partial class NpcBrain
{
    // 等待和回来各自记忆最近说过的句子。玩家随时可以改变主意，不套用问答的三秒冷却。
    private static readonly Dictionary<Persona, (string[] Wait, string[] Resume)> WaitingLines = new()
    {
        [Persona.安静] = (
            ["……嗯。我就在这儿等你。", "不用赶。回来的时候，往这边看就好。"],
            ["……你回来啦。走吧。", "听见脚步声，就知道是你。一起走吧。"]),
        [Persona.元气] = (
            ["好呀！我就在这儿，保证一步也不挪！", "收到！回来时记得冲我挥挥手呀！"],
            ["你回来啦！走吧走吧，下一站去哪儿？", "嘿！等到你啦！这回咱们一起去！"]),
        [Persona.傲娇] = (
            ["行啦，我就在这儿。你可别让我等太久。", "去吧去吧，我又不会乱跑……你倒是记得回来啊。"],
            ["总算回来啦！谁说我着急了？走吧。", "哼，还知道回来接我。走啦，这回别丢下我。"]),
        [Persona.弱气] = (
            ["那、那个……我在这里等，你会回来接我的吧？", "好……我不乱走，这样你就能找到我了。"],
            ["啊，你回来啦……我可以跟着你了吧？", "太好了……那、那我跟紧你。"]),
        [Persona.儒雅] = (
            ["你且去忙，我在此处候你。", "不必匆忙。我留在这里，正好看看风景。"],
            ["你回来了。余下的路，我们同行吧。", "来得正好。走吧，路上慢慢说。"]),
        [Persona.痞气] = (
            ["成，我就在这儿给你占个地儿。", "去吧，我替你看着这块地，丢不了。"],
            ["哟，舍得回来接我啦？走着！", "嘿，可算等着你了。带路吧，老大。"]),
        [Persona.冷峻] = (
            ["明白。原地等你。", "我守在这儿。小心些。"],
            ["回来了。走。", "平安就好。继续赶路。"]),
        [Persona.憨直] = (
            ["好！你说在这儿，那我就站这儿。", "你放心去办事，回头准能在这儿找着我！"],
            ["你回来啦！瞧，我一步都没挪！", "走吧！有东西要拎就给我。"]),
    };

    internal bool CanChangeWait(NpcMotion motion, bool wait)
        => motion.WaitingHere != wait && !Leaving && !motion.IsJumping && CanControl(motion);

    internal bool ChangeWait(NpcMotion motion, bool wait)
    {
        if (!CanChangeWait(motion, wait)) return false;

        // 玩家主动关掉了跟随，只解除等待，不承诺一起出发，也不改写个人配置。
        if (!wait && !motion.FollowConfigured)
        {
            motion.SetWaitingHere(false);
            return true;
        }
        if (!WaitingLines.TryGetValue(CurrentPersona, out var lines)) return false;

        // 禁止回应随机插入手势，避免起步被新动作挡住。
        var suppress = SuppressGestureAndChatter;
        try
        {
            SuppressGestureAndChatter = true;
            if (!SpeakPool(wait ? "waitHere" : "resumeFollow", wait ? lines.Wait : lines.Resume, force: true))
                return false;
        }
        finally { SuppressGestureAndChatter = suppress; }

        EndRest();
        motion.SetWaitingHere(wait);
        return true;
    }
}
