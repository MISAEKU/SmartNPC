using System;
using System.Collections.Generic;

namespace SmartNpc.Core;

/// <summary>
/// 职业台词（v0.18.51）。
///
/// <para>玩家一切职业，她说一句跟<b>这个职业</b>有关、又<b>符合她自己性格</b>的话。
/// 例如同样是看到你换成骑士：安静说"……又要站在最前面了吗"，元气说"骑士！好帅！",
/// 傲娇说"哼，又去当肉盾，笨蛋"，弱气说"那个……会很危险吧……"。</para>
///
/// <para>⚠️⚠️ 触发纪律（用户明确要求）：
/// <b>切换后只触发一次</b> —— 记下当前职业，下次必须切到<b>与现在不同</b>的职业才会再说。
/// 所以"切了又切回来"会各说一次（因为每一次都是真的变了），
/// 而"没换职业"永远一句都不会冒出来。</para>
///
/// <para><b>为什么按名字而不是按行号索引</b>：ClassJob 的行号表我不打算硬背 ——
/// 万一记错一个，那整个职业就永远匹配不上。这里改成<b>按职业名匹配</b>：
/// 名字由 <c>NpcController</c> 从 Lumina 的 <c>ClassJob</c> 表里查出来（同一个行号），
/// 拿到中文名再来这张表查台词。名字对不上时退到<b>职能台词</b>（坦克 / 治疗 / …），
/// 职能也对不上就一句都不说 —— 绝不硬套。</para>
/// </summary>
public static partial class NpcJobLines
{
    /// <summary>职能名（用于兜底，也是面板显示用）。</summary>
    public static class Role
    {
        public const string 坦克 = "坦克";
        public const string 治疗 = "治疗";
        public const string 近战 = "近战";
        public const string 远敏 = "远敏";
        public const string 法系 = "法系";
        public const string 生产 = "生产";
        public const string 采集 = "采集";
    }

    /// <summary>职业名 → 职能。国服客户端 Lumina 读出来的名字就是这些。</summary>
    private static readonly Dictionary<string, string> JobRoles = new(StringComparer.Ordinal)
    {
        // ── 坦克 ──
        ["骑士"]     = Role.坦克,
        ["战士"]     = Role.坦克,
        ["暗黑骑士"] = Role.坦克,
        ["绝枪战士"] = Role.坦克,

        // ── 治疗 ──
        ["白魔法师"] = Role.治疗,
        ["学者"]     = Role.治疗,
        ["占星术士"] = Role.治疗,
        ["贤者"]     = Role.治疗,

        // ── 近战 ──
        ["武僧"]     = Role.近战,
        ["龙骑士"]   = Role.近战,
        ["忍者"]     = Role.近战,
        ["武士"]     = Role.近战,
        ["钐镰客"]   = Role.近战,
        ["蝰蛇剑士"] = Role.近战,

        // ── 远敏 ──
        ["吟游诗人"] = Role.远敏,
        ["机工士"]   = Role.远敏,
        ["舞者"]     = Role.远敏,

        // ── 法系 ──
        ["黑魔法师"] = Role.法系,
        ["召唤师"]   = Role.法系,
        ["赤魔法师"] = Role.法系,
        ["绘灵法师"] = Role.法系,
        ["青魔法师"] = Role.法系,

        // ── 生产 ──
        ["木工"]     = Role.生产,
        ["锻铁"]     = Role.生产,
        ["铸甲"]     = Role.生产,
        ["雕金"]     = Role.生产,
        ["制革"]     = Role.生产,
        ["裁缝"]     = Role.生产,
        ["炼金"]     = Role.生产,
        ["烹饪"]     = Role.生产,

        // ── 采集 ──
        ["采矿"]     = Role.采集,
        ["园艺"]     = Role.采集,
        ["捕鱼"]     = Role.采集,
    };

    /// <summary>职业名 → 人格 → 台词（每个职业每种人格 2 条）。</summary>
        private static readonly Dictionary<string, Dictionary<NpcBrain.Persona, string[]>> ByJob = new(StringComparer.Ordinal)
    {
        // ══════════ 坦克：挡在前面的人 ══════════
        ["骑士"] = new()
        {
            [NpcBrain.Persona.安静] = ["……盾和誓言，都在你身上呢。", "你站在最前面……后面有我呢。"],
            [NpcBrain.Persona.元气] = ["骑士！举盾的样子超可靠！", "有你在前面，我就什么都不怕了！"],
            [NpcBrain.Persona.傲娇] = ["哼，又冲在最前面。……别受伤啦，笨蛋。", "……我、我才不是担心你！只是你倒下了，谁陪我嘛。"],
            [NpcBrain.Persona.弱气] = ["盾看起来好沉……你、你要小心呀……", "你会站在最前面吧……我会在后面看着你的……"],
        },
        ["战士"] = new()
        {
            [NpcBrain.Persona.安静] = ["斧头很重吧。……你拿得动。", "受了伤也不退……我一直看着呢。"],
            [NpcBrain.Persona.元气] = ["战士！一斧头一个，太猛啦！", "哇——超有气势！"],
            [NpcBrain.Persona.傲娇] = ["……又挑硬扛的。别、别太逞强啦。", "哼，力气还不小嘛。……血别掉太多哦。"],
            [NpcBrain.Persona.弱气] = ["看着就好痛……你、你一定要小心……", "要是受伤了……一定马上告诉我，好吗？"],
        },
        ["暗黑骑士"] = new()
        {
            [NpcBrain.Persona.安静] = ["黑衣很适合你……不过，别一个人扛着。", "你的过去太沉，我分担不了……但我会站在看得见你的地方。"],
            [NpcBrain.Persona.元气] = ["暗黑骑士！大剑超——帅！", "好酷！那股黑色的气场，绝了！"],
            [NpcBrain.Persona.傲娇] = ["……装深沉，还挺像回事。……可别什么都自己扛啦。", "哼，一副寂寞兮兮的样子。……想说就说嘛，我听着呢。"],
            [NpcBrain.Persona.弱气] = ["那身黑衣……看起来有点寂寞……", "我哪儿也不去，就在这儿陪着你……"],
        },
        ["绝枪战士"] = new()
        {
            [NpcBrain.Persona.安静] = ["枪刃啊……拔刀和开火，都在同一双手里。", "……真利落。我看着就好。"],
            [NpcBrain.Persona.元气] = ["枪刃！砰砰砰！超带感！", "又帅又利落！"],
            [NpcBrain.Persona.傲娇] = ["……动作倒利落。别、别割到自己哦。", "哼，耍帅倒是很在行嘛。……不过，还耍得挺好看。"],
            [NpcBrain.Persona.弱气] = ["我、我不太懂……不过，你也要小心呀……", "好大的刀……你、你拿着它要小心呀……"],
        },

        // ══════════ 治疗：把人拉回来的人 ══════════
        ["白魔法师"] = new()
        {
            [NpcBrain.Persona.安静] = ["白色的光，好暖……你总是先救别人。", "光都分给大家了……我看着你就好。"],
            [NpcBrain.Persona.元气] = ["白魔法师！治疗就拜托你啦！", "白色的光又漂亮又温柔！"],
            [NpcBrain.Persona.傲娇] = ["……又要去照顾别人啦。你自己也别硬撑嘛。", "哼，光顾着给别人加血。……我、我才不用你操心呢。"],
            [NpcBrain.Persona.弱气] = ["颜色好温柔……我、我也想帮上忙……", "你会把大家治好的吧……我会一直为你加油的……"],
        },
        ["学者"] = new()
        {
            [NpcBrain.Persona.安静] = ["书和小妖精……你总是先算好三步才动。", "你靠的从来不是运气……这样，我挺安心的。"],
            [NpcBrain.Persona.元气] = ["学者！还有小妖精！好可爱！", "捧着书的样子，好聪明呀！"],
            [NpcBrain.Persona.傲娇] = ["哼，就你鬼点子多。……不过嘛，算得准是好事啦。", "……别光顾着算别人，也把自己算进去嘛。"],
            [NpcBrain.Persona.弱气] = ["那个……你看上去懂得好多……我能跟着学吗？", "你的小妖精……好可爱呀……"],
        },
        ["占星术士"] = new()
        {
            [NpcBrain.Persona.安静] = ["星星会跟你说什么呢……我有点想知道。", "命运什么的，我信你手里的牌。"],
            [NpcBrain.Persona.元气] = ["占星！星星好漂亮！", "今天会抽到好牌吗？"],
            [NpcBrain.Persona.傲娇] = ["哼，靠运气的事。……抽到好牌可要分我点好运哦。", "……牌算得准不准，我可盯着呢。别出错啦。"],
            [NpcBrain.Persona.弱气] = ["星星……好漂亮……", "我的运气……会变好吗……"],
        },
        ["贤者"] = new()
        {
            [NpcBrain.Persona.安静] = ["切开，再缝合……你的手真稳。", "手这么冷静……我看着就安心。"],
            [NpcBrain.Persona.元气] = ["贤者！有你这医术，太安心了！", "又冷静又帅！"],
            [NpcBrain.Persona.傲娇] = ["……手倒是挺稳的嘛。……别把自己也累成病人啦。", "哼，一副从容不迫的样子。……累了要老实说哦。"],
            [NpcBrain.Persona.弱气] = ["看起来好难……你居然都会，好厉害……", "我都有点不敢看了……可是好佩服你……"],
        },

        // ══════════ 近战：贴上去的人 ══════════
        ["武僧"] = new()
        {
            [NpcBrain.Persona.安静] = ["拳头起落的声音……很好听。", "总在动个不停……你也不喜欢停下来吧。"],
            [NpcBrain.Persona.元气] = ["武僧！出拳快得看不清啦！", "拳拳到肉，看得我直叫好！"],
            [NpcBrain.Persona.傲娇] = ["哼，动来动去的，闲不下来嘛。……别脱力了哦。", "……手速倒挺快。……别把自己转晕啦。"],
            [NpcBrain.Persona.弱气] = ["好快……我都快看不清了……", "一直这样动……会不会很累呀……"],
        },
        ["龙骑士"] = new()
        {
            [NpcBrain.Persona.安静] = ["跳得真高……在空中那一瞬，我每次都看着。", "……落下来的时候，我在下面等你。"],
            [NpcBrain.Persona.元气] = ["龙骑士！跳得好高！", "飞起来啦——！太威风了！"],
            [NpcBrain.Persona.傲娇] = ["又往高处跳。……摔了我就笑你哦。才、才不是担心呢。", "……跳得还挺好看嘛。……落地要站稳哦。"],
            [NpcBrain.Persona.弱气] = ["好高……我、我有点怕……", "落地时……千万要小心呀……"],
        },
        ["忍者"] = new()
        {
            [NpcBrain.Persona.安静] = ["影子好多……你结印的手真快。", "你总是一下出现，一下又不见……我都习惯了。"],
            [NpcBrain.Persona.元气] = ["忍者！手里剑！咻——！", "一晃眼就不见影啦，真绝！"],
            [NpcBrain.Persona.傲娇] = ["哼，总是神出鬼没的。……别消失太久嘛。", "……要消失也先吱个声啦。……我会去找的哦。"],
            [NpcBrain.Persona.弱气] = ["怎么忽然不见了……吓我一跳……", "别突然消失好不好……我会不安的……"],
        },
        ["武士"] = new()
        {
            [NpcBrain.Persona.安静] = ["刀好快……拔刀的那一瞬，连风都停了。", "一刀两断……你看得真准。"],
            [NpcBrain.Persona.元气] = ["武士！居合超——帅！", "就一刀！干净利落，漂亮！"],
            [NpcBrain.Persona.傲娇] = ["……刀倒是玩得不错。别把手割到啦，笨蛋。", "哼，就爱耍刀。……不过嘛，确实挺好看。"],
            [NpcBrain.Persona.弱气] = ["刀好锋利……你、你小心别伤到手呀……", "刚才那一刀……我眼睛都看直了……"],
        },
        ["钐镰客"] = new()
        {
            [NpcBrain.Persona.安静] = ["镰刀这么长……你和什么东西做过交易吗？", "影子会替你出手……我有点在意，不过不问了。"],
            [NpcBrain.Persona.元气] = ["钐镰客！好大一把！", "挥起来超有气势！"],
            [NpcBrain.Persona.傲娇] = ["哼，搞得神神秘秘的。……别让那玩意靠太近啦。", "……那把镰刀，可别伤到自己哦。"],
            [NpcBrain.Persona.弱气] = ["那把镰刀……看着有点吓人……", "我会乖乖待着的……不过，别靠太近哦……"],
        },
        ["蝰蛇剑士"] = new()
        {
            [NpcBrain.Persona.安静] = ["两把刀……像蛇一样，缠在一起。", "你的手啊……比看上去还要忙。"],
            [NpcBrain.Persona.元气] = ["双剑！好快好快！", "像蛇一样！快得我眼花啦！"],
            [NpcBrain.Persona.傲娇] = ["喂，花架子还挺多。……不过嘛，还挺利落。", "……喂喂，别把自己绕进去啦，笨蛋。"],
            [NpcBrain.Persona.弱气] = ["两把剑……好厉害呀……", "用的时候会不会割到手……我好担心……"],
        },

        // ══════════ 远敏：站得稍远的人 ══════════
        ["吟游诗人"] = new()
        {
            [NpcBrain.Persona.安静] = ["琴声真好听……边弹边射，也一点都不乱。", "你的歌……我每次都听的。"],
            [NpcBrain.Persona.元气] = ["诗人！你唱歌，我也跟着哼～", "弓和琴！又帅又好听！"],
            [NpcBrain.Persona.傲娇] = ["哼，又抱着琴在那儿弹。……唱得嘛，还凑合吧。", "……弹给我听也不是不行啦。才、才没有想听呢。"],
            [NpcBrain.Persona.弱气] = ["琴声……好好听……", "可、可以再弹一次吗……"],
        },
        ["机工士"] = new()
        {
            [NpcBrain.Persona.安静] = ["机械的声音……蒸汽和齿轮，都在你手里呢。", "从你手里做出来的东西，都很精巧。"],
            [NpcBrain.Persona.元气] = ["机工！机器人！砰砰砰！", "好热闹！超有趣！"],
            [NpcBrain.Persona.傲娇] = ["哼，一堆小玩具。……坏了可别硬修哦。", "……叮叮当当的。别把自己炸到啦，笨蛋。"],
            [NpcBrain.Persona.弱气] = ["这些机械好厉害……我、我看不太懂……", "声音有点吵……不过真的好厉害……"],
        },
        ["舞者"] = new()
        {
            [NpcBrain.Persona.安静] = ["舞步真轻……连你的影子都跟着在跳。", "看的人，都会跟着高兴起来……这就是你的舞。"],
            [NpcBrain.Persona.元气] = ["舞者！转圈圈！我也要跳！", "好漂亮！我也想学！"],
            [NpcBrain.Persona.傲娇] = ["哼，就知道转圈圈。……跳得倒是挺好看啦。", "……要跳就好好跳嘛。我、我会看着的哦。"],
            [NpcBrain.Persona.弱气] = ["好、好漂亮……", "我也好想学……可以吗？"],
        },

        // ══════════ 法系：把魔力捏成形的人 ══════════
        ["黑魔法师"] = new()
        {
            [NpcBrain.Persona.安静] = ["火烧得很大……你站着不动的那会儿，我都在看着你。", "冰和火在你手里来回换……动静不小，你倒很安静。"],
            [NpcBrain.Persona.元气] = ["黑魔！大爆炸！轰——！", "哇，这魔法太震撼了！"],
            [NpcBrain.Persona.傲娇] = ["哼，又在玩火。……小心别燎到自己啦，笨蛋。", "……咏唱别被打断哦。后面有我给你看着呢。"],
            [NpcBrain.Persona.弱气] = ["这火……也太大了吧……", "我离远一点看就好……你要小心呀……"],
        },
        ["召唤师"] = new()
        {
            [NpcBrain.Persona.安静] = ["它们都听你的话……书里住了不少东西呢。", "你唤出来的伙伴，都愿意跟着你。"],
            [NpcBrain.Persona.元气] = ["召唤兽！好可爱！", "哇，又出来一只！"],
            [NpcBrain.Persona.傲娇] = ["哼，让人家帮忙。……那些小家伙倒挺听你话嘛。", "……别、别一口气叫那么多啦，看你累的。"],
            [NpcBrain.Persona.弱气] = ["它们会咬人吗……我、我有点怕……", "好厉害……能叫出这么多呀……"],
        },
        ["赤魔法师"] = new()
        {
            [NpcBrain.Persona.安静] = ["红色和黑色，都很衬你……你连挥剑都像在跳舞。", "又能打又能救人……你总是比别人多想一步。"],
            [NpcBrain.Persona.元气] = ["赤魔！又帅又能奶！", "细剑超优雅！"],
            [NpcBrain.Persona.傲娇] = ["哼，花样这么多。……不过，确实挺好看的。", "……又要打又要救人，累了可要吭声啊。"],
            [NpcBrain.Persona.弱气] = ["好优雅呀……", "像从画里走出来的一样……"],
        },
        ["绘灵法师"] = new()
        {
            [NpcBrain.Persona.安静] = ["你画的东西会成真……颜色在你手里，像活着一样。", "……要是我也能画出来就好了。算了，没什么。"],
            [NpcBrain.Persona.元气] = ["哇，画得跟活的一样！", "哇，画出来啦！"],
            [NpcBrain.Persona.傲娇] = ["哼，涂涂画画的。……画得嘛，还算顺眼啦。", "……要画就画我嘛。……才、才没有想让你画呢！"],
            [NpcBrain.Persona.弱气] = ["画得好漂亮……我也想学……", "那个……能画一张给我吗……"],
        },
        ["青魔法师"] = new()
        {
            [NpcBrain.Persona.安静] = ["学别人的招式啊……你收集的东西，都挺奇怪的。", "见过的东西，你都能变成自己的……真聪明。"],
            [NpcBrain.Persona.元气] = ["青魔！又学会新招啦！", "哇，这是什么招式啊？"],
            [NpcBrain.Persona.傲娇] = ["哼，尽学些乱七八糟的。……不过嘛，还挺有意思。", "……又去跟魔物学怪招啦。别被咬到哦。"],
            [NpcBrain.Persona.弱气] = ["刚才那招……好特别呀……", "我其实看不太懂……不过好像很厉害……"],
        },

        // ══════════ 生产：把材料变成东西的人 ══════════
        ["木工"] = new()
        {
            [NpcBrain.Persona.安静] = ["木头的味道……你手里的东西，慢慢就有形状了。", "你做出来的东西……都带着你的手感呢。"],
            [NpcBrain.Persona.元气] = ["木工！在做家具吗？", "敲敲打打！好好玩！"],
            [NpcBrain.Persona.傲娇] = ["哼，又在跟木头较劲。……做完了要给我看看哦。", "……喂，别敲到手啦，笨蛋。"],
            [NpcBrain.Persona.弱气] = ["木头……闻起来好香呀……", "要递工具的话……我可以帮忙……"],
        },
        ["锻铁"] = new()
        {
            [NpcBrain.Persona.安静] = ["火很旺……铁烧红了，就最听话。", "你敲出来的东西，一看就很结实。"],
            [NpcBrain.Persona.元气] = ["锻铁！这么热还这么帅！", "铛铛铛！好有节奏！"],
            [NpcBrain.Persona.傲娇] = ["哼，热得一身汗。……小心别烫到哦。", "……做好了先给自己用嘛。别老想着别人啦。"],
            [NpcBrain.Persona.弱气] = ["好热呀……你、你小心别烫到……", "火花溅起来……有点吓人……不过好厉害呀……"],
        },
        ["铸甲"] = new()
        {
            [NpcBrain.Persona.安静] = ["在做护甲吗……一层一层敲出来的，真结实。", "你做的甲，会替谁挡下那一下呢。"],
            [NpcBrain.Persona.元气] = ["铸甲！做盔甲！", "铛铛！这盔甲真气派！"],
            [NpcBrain.Persona.傲娇] = ["哼，敲个没完。……手可别砸到哦，笨蛋。", "……做好了记得先给自己穿一件啦。"],
            [NpcBrain.Persona.弱气] = ["看起来好重呀……", "你、你当心别砸到手呀……"],
        },
        ["雕金"] = new()
        {
            [NpcBrain.Persona.安静] = ["细活……小小的东西，最费神了。", "亮闪闪的东西到了你手里，都会变得好看。"],
            [NpcBrain.Persona.元气] = ["雕金！亮晶晶！", "哇——亮闪闪的好漂亮！"],
            [NpcBrain.Persona.傲娇] = ["哼，尽弄些小玩意儿。……不过做得还挺精致嘛。", "……眼睛别太累哦。……好歹歇一会儿啦。"],
            [NpcBrain.Persona.弱气] = ["好精细呀……我怕一不小心弄坏了……", "亮亮的……好漂亮……"],
        },
        ["制革"] = new()
        {
            [NpcBrain.Persona.安静] = ["皮子的味道……软的东西，也得慢慢来。", "鞣过的皮……会记得你的手。"],
            [NpcBrain.Persona.元气] = ["制革！这是在做什么包呀？", "摸起来软软的呢！"],
            [NpcBrain.Persona.傲娇] = ["哼，这味道可真够呛。……不过做好了倒挺好看嘛。", "……弄完记得洗洗手哦。"],
            [NpcBrain.Persona.弱气] = ["是有点味道……不过摸起来很舒服……", "软软的……做工好厉害呀……"],
        },
        ["裁缝"] = new()
        {
            [NpcBrain.Persona.安静] = ["针线这么细……你做的衣服，我看着就想穿。", "一针一线都慢……耐心这件事上，你真的厉害。"],
            [NpcBrain.Persona.元气] = ["裁缝！你在做什么衣服？我也要一件！", "我也想穿你做的衣服！"],
            [NpcBrain.Persona.傲娇] = ["哼，缝缝补补的。……给我做一件的话，我、我倒是能收下啦。", "……别熬太晚哦，早点睡嘛。"],
            [NpcBrain.Persona.弱气] = ["那个……能帮我做一件吗……", "这针线活做得真好呀……"],
        },
        ["炼金"] = new()
        {
            [NpcBrain.Persona.安静] = ["瓶瓶罐罐……气味有点冲，不过你在就好。", "你调的那些东西，能救人也能伤人……小心些啊。"],
            [NpcBrain.Persona.元气] = ["炼金！做药水！", "咕嘟咕嘟！像魔法！"],
            [NpcBrain.Persona.傲娇] = ["哼，又在那儿熬煮什么。……小心别炸啦。", "……做好了记得先给自己留一份哦。"],
            [NpcBrain.Persona.弱气] = ["那个……会不会有危险……", "气味有点刺鼻……可是好厉害呀……"],
        },
        ["烹饪"] = new()
        {
            [NpcBrain.Persona.安静] = ["好香啊……你做的饭，我想第一个尝。", "你把心思都煮进去了……尝得出来的。"],
            [NpcBrain.Persona.元气] = ["烹饪！有好吃的吗？", "我也要吃！给我留一口嘛～"],
            [NpcBrain.Persona.傲娇] = ["哼，又在做吃的。……那个，可别忘了我那份哦。", "……别光顾着给别人，自己也要吃啦。"],
            [NpcBrain.Persona.弱气] = ["好香呀……我能尝一口吗……", "那个……要帮忙吗……我、我可以洗菜……"],
        },

        // ══════════ 采集：肯等的人 ══════════
        ["采矿"] = new()
        {
            [NpcBrain.Persona.安静] = ["石头里有东西……你每一下，都敲得很稳。", "地下的东西又不会跑……你有的是耐心。"],
            [NpcBrain.Persona.元气] = ["采矿！挖到宝了吗？", "铛铛铛！挖矿去咯！"],
            [NpcBrain.Persona.傲娇] = ["哼，灰头土脸的。……挖到好东西要告诉我哦。", "……别往太深的地方钻啦，笨蛋。"],
            [NpcBrain.Persona.弱气] = ["那个……这里会不会塌下来呀……", "看着好辛苦……我、我帮你拎着吧……"],
        },
        ["园艺"] = new()
        {
            [NpcBrain.Persona.安静] = ["草木的味道……你蹲下去的样子，很温柔。", "你认得每一片叶子……我认得你就够了。"],
            [NpcBrain.Persona.元气] = ["园艺！在采什么花呀？", "哇，好漂亮的花！"],
            [NpcBrain.Persona.傲娇] = ["哼，摆弄花草。……采到好看的，记得分我一朵嘛。", "……别让树枝刮到哦。"],
            [NpcBrain.Persona.弱气] = ["花……好漂亮……", "我、我也想帮忙采花……"],
        },
        ["捕鱼"] = new()
        {
            [NpcBrain.Persona.安静] = ["水很静……等鱼上钩的时候，你一点也不急。", "你等得起……这一点，我挺喜欢的。"],
            [NpcBrain.Persona.元气] = ["钓鱼！钓到大鱼了吗？", "扑通扑通！好有趣！"],
            [NpcBrain.Persona.傲娇] = ["哼，又坐那儿发呆。……钓到了要拿给我看看哦。", "……离水边别太近啦，小心点。"],
            [NpcBrain.Persona.弱气] = ["水边……会不会很滑呀……", "好安静呀……待着还挺舒服的……"],
        },
    };

    /// <summary>
    /// 职能兜底台词（职业名对不上时用：比如客户端语言变了、或新版本加了新职业）。
    /// </summary>
        private static readonly Dictionary<string, Dictionary<NpcBrain.Persona, string[]>> ByRole = new(StringComparer.Ordinal)
    {
        [Role.坦克] = new()
        {
            [NpcBrain.Persona.安静] = ["站在最前面的人……后面就交给我吧。", "你挡在前面……我就看着你的背。"],
            [NpcBrain.Persona.元气] = ["坦克！最前面交给你啦！", "有你在，好安心！"],
            [NpcBrain.Persona.傲娇] = ["……又冲最前面。别受伤哦，我会担心的嘛。", "哼，挡前面就挡吧。……我、我会好好看着你的。"],
            [NpcBrain.Persona.弱气] = ["会、会很危险吧……", "一定、一定要小心呀……"],
        },
        [Role.治疗] = new()
        {
            [NpcBrain.Persona.安静] = ["你总是先留意到每个人的伤。", "光好暖……你总是先想到别人。"],
            [NpcBrain.Persona.元气] = ["治疗！拜托你啦！", "这光暖暖的，好温柔！"],
            [NpcBrain.Persona.傲娇] = ["……又要去照顾别人啦。你自己也别忘了哦。", "哼，光顾着给别人回血。……累了要告诉我嘛，笨蛋。"],
            [NpcBrain.Persona.弱气] = ["那个……我也能帮上忙吗……", "治疗的光……好温柔……"],
        },
        [Role.近战] = new()
        {
            [NpcBrain.Persona.安静] = ["贴得这么近……你的动作，我都能看清。", "近处的东西，你总是处理得很快。"],
            [NpcBrain.Persona.元气] = ["近战！冲上去！", "冲上去的样子真帅！"],
            [NpcBrain.Persona.傲娇] = ["哼，贴那么近，也不怕危险嘛。……别冲太深哦。", "……要冲就冲吧。……我、我跟着你就是啦。"],
            [NpcBrain.Persona.弱气] = ["离得好近……我、我有点怕……", "这么近……会很危险吧……"],
        },
        [Role.远敏] = new()
        {
            [NpcBrain.Persona.安静] = ["站在稍远的地方……你的箭，能飞得很远呢。", "远处的事，你总是先看见。"],
            [NpcBrain.Persona.元气] = ["远程！每一发都那么准！", "咻——！好帅！"],
            [NpcBrain.Persona.傲娇] = ["哼，躲后头倒舒服嘛。……不过，那样安全些啦。", "……射得挺准嘛。……别太靠前哦。"],
            [NpcBrain.Persona.弱气] = ["站远一点……会安全些吧……", "好厉害呀……隔那么远也打得到……"],
        },
        [Role.法系] = new()
        {
            [NpcBrain.Persona.安静] = ["咏唱的时候……真安静。", "魔法在你手里，慢慢成形。"],
            [NpcBrain.Persona.元气] = ["法系！魔法好漂亮！", "轰——！帅得我直拍手！"],
            [NpcBrain.Persona.傲娇] = ["哼，又在那儿念念有词。……小心咏唱被打断哦。", "……放心念嘛，周围我帮你看着。"],
            [NpcBrain.Persona.弱气] = ["这魔法……好漂亮呀……", "我看不太懂……不过真的好厉害……"],
        },
        [Role.生产] = new()
        {
            [NpcBrain.Persona.安静] = ["你的手在动……做出来的东西，会带着你的味道。", "你慢慢地把材料，变成了别的东西。"],
            [NpcBrain.Persona.元气] = ["在生产什么呀？我也来帮忙！", "哇，你这双手也太巧了吧！"],
            [NpcBrain.Persona.傲娇] = ["哼，闲不住嘛。……折腾完了，要拿给我看看哦。", "……别忙太晚啦，记得早点睡哦。"],
            [NpcBrain.Persona.弱气] = ["要我给你打下手吗？", "你手真巧……不像我，什么都不会……"],
        },
        [Role.采集] = new()
        {
            [NpcBrain.Persona.安静] = ["在找东西呢……慢慢来，我陪你。", "你把时间花在等和找上……我挺喜欢这样的你。"],
            [NpcBrain.Persona.元气] = ["采集！找到好东西了吗？", "我帮你一起找！"],
            [NpcBrain.Persona.傲娇] = ["哼，到处翻东西。……找到了记得叫我一声嘛。", "……别走太远啦，坏蛋。……我会不放心的哦。"],
            [NpcBrain.Persona.弱气] = ["我也来一起找吧……", "别走太远，好不好……"],
        },
    };

    /// <summary>
    /// 名字没查出来时的<b>兜底</b>（v0.18.51）。
    ///
    /// <para>ClassJob 表读不出来（换语言客户端、数据没解压完）时用它 ——
    /// 至少她对"你换了职业"这件事有反应，而不是一声不吭。</para>
    /// </summary>
        private static readonly Dictionary<NpcBrain.Persona, string[]> GenericPools = new()
    {
        [NpcBrain.Persona.儒雅] = ["这身行头倒是很衬你。", "今日又有新打算了？我洗耳恭听。"],
        [NpcBrain.Persona.痞气] = ["哟，又换了身行头，打算露一手？", "这回玩什么花样？算我一个。"],
        [NpcBrain.Persona.冷峻] = ["换好了？走。", "你忙你的。我守在这儿。"],
        [NpcBrain.Persona.憨直] = ["这套我还没见过呢，真精神！", "又有活儿啦？我能搭把手不？"],
        [NpcBrain.Persona.安静] = ["……换了吗。", "新的东西。我看着就好。"],
        [NpcBrain.Persona.元气] = ["换职业啦！换什么了！", "不管换成什么我都跟着你！"],
        [NpcBrain.Persona.傲娇] = ["哼，又换了。……不、不过我会跟着的。", "……换就换呗。别、别受伤就行。"],
        [NpcBrain.Persona.弱气] = ["换、换了吗……", "不管换成什么……我都会跟着的……"],
    };

    /// <summary>职业名 → 台词（找不到返回 null）。</summary>
    public static string[]? Lines(NpcBrain.Persona persona, string? jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName))
            return null;

        return ByJob.TryGetValue(jobName!.Trim(), out var byPersona)
            && byPersona.TryGetValue(persona, out var lines)
                ? lines
                : null;
    }

    /// <summary>职能 → 台词（兜底；找不到返回 null）。</summary>
    public static string[]? RoleLines(NpcBrain.Persona persona, string role)
        => ByRole.TryGetValue(role, out var byPersona)
        && byPersona.TryGetValue(persona, out var lines)
            ? lines
            : null;

    /// <summary>职业名 → 职能名；不认识返回空串。</summary>
    public static string RoleOf(string? jobName)
        => !string.IsNullOrWhiteSpace(jobName)
        && JobRoles.TryGetValue(jobName!.Trim(), out var role)
            ? role
            : string.Empty;

    /// <summary>
    /// 取这个职业的台词：先按职业名，取不到就退到<b>职能</b>台词，再取不到返回 null（不说）。
    /// </summary>
    public static string[]? LinesWithFallback(NpcBrain.Persona persona, string? jobName)
    {
        var direct = Lines(persona, jobName);
        if (direct is not null)
            return direct;

        var role = RoleOf(jobName);
        return role.Length > 0 ? RoleLines(persona, role) : null;
    }

    /// <summary>名字没查出来时的兜底台词。</summary>
    public static string[]? GenericLines(NpcBrain.Persona persona)
        => GenericPools.TryGetValue(persona, out var lines) ? lines : null;

    // ── 行号兜底表（v0.18.52）───────────────────────────────────────
    //
    // 【用户反馈】"生产采集类的切换台词似乎有问题，总是只触发'XXX……换了吗。'这类无指向的"。
    // 那句正是 **GenericLines**（最外层兜底）⇒ 说明职业名根本没匹配上。
    //
    // 名字匹配失败有几种可能：客户端语言/译名和我写的 key 不一致、
    // RowRef 取不到 Name、或者行号落在表里没覆盖的职业上。
    // 所以再补一层**按行号**的兜底 —— ClassJob 的行号从 2.x 起就没变过，很稳。
    //
    // ⚠️ 这一层只在"名字没匹配上"时才用，不是主力路径。
    //    就算这里某行记错了，也只是那一个职业退到职能台词，不会像名字那样整体落空。
    private static readonly Dictionary<uint, string> ByRowId = new()
    {
        // 战斗职业（job）
        [19] = "骑士",   [20] = "武僧",   [21] = "战士",   [22] = "龙骑士",
        [23] = "吟游诗人", [24] = "白魔法师", [25] = "黑魔法师", [27] = "召唤师",
        [28] = "学者",   [30] = "忍者",   [31] = "机工士", [32] = "暗黑骑士",
        [33] = "占星术士", [34] = "武士",   [35] = "赤魔法师", [36] = "青魔法师",
        [37] = "绝枪战士", [38] = "舞者",   [39] = "钐镰客", [40] = "贤者",
        [41] = "蝰蛇剑士", [42] = "绘灵法师",

        // 基础职业（class，没转职时读到的就是这些）
        [1]  = "骑士",     // 剑术师 → 归到骑士那条线
        [2]  = "武僧",     // 格斗家
        [3]  = "战士",     // 斧术师
        [4]  = "龙骑士",   // 枪术师
        [5]  = "吟游诗人", // 弓术师
        [6]  = "白魔法师", // 幻术师
        [7]  = "黑魔法师", // 咒术师
        [26] = "召唤师",   // 秘术师
        [29] = "忍者",     // 双剑师

        // 生产
        [8]  = "木工", [9]  = "锻铁", [10] = "铸甲", [11] = "雕金",
        [12] = "制革", [13] = "裁缝", [14] = "炼金", [15] = "烹饪",

        // 采集
        [16] = "采矿", [17] = "园艺", [18] = "捕鱼",
    };

    /// <summary>
    /// 职业名的<b>别名</b>：万一客户端译名和我写的 key 差一点（多一个"师/匠"之类），
    /// 也能对上。键 = 客户端可能返回的名字，值 = 表里的标准 key。
    /// </summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["木工师"] = "木工", ["锻铁师"] = "锻铁", ["铸甲师"] = "铸甲", ["雕金师"] = "雕金",
        ["制革师"] = "制革", ["裁缝师"] = "裁缝", ["炼金师"] = "炼金", ["烹饪师"] = "烹饪",
        ["采矿师"] = "采矿", ["园艺师"] = "园艺", ["捕鱼师"] = "捕鱼",
        ["锻铁匠"] = "锻铁", ["铸甲匠"] = "铸甲", ["雕金匠"] = "雕金",
        ["暗黑骑士"] = "暗黑骑士",
        ["白魔"] = "白魔法师", ["黑魔"] = "黑魔法师", ["赤魔"] = "赤魔法师",
        ["青魔"] = "青魔法师", ["召唤"] = "召唤师", ["占星"] = "占星术士",
        ["龙骑"] = "龙骑士", ["诗人"] = "吟游诗人", ["机工"] = "机工士",
        ["绝枪"] = "绝枪战士", ["钐镰"] = "钐镰客", ["蝰蛇"] = "蝰蛇剑士",
        ["绘灵"] = "绘灵法师",
    };

    /// <summary>上一次解析是从哪一层拿到的（诊断用：名字 / 别名 / 行号 / 未匹配）。</summary>
    public static string LastResolved { get; private set; } = string.Empty;

    /// <summary>
    /// 把"行号 + Lumina 名字"解析成表里的职业 key。三层兜底，绝不留空手：
    /// ① 名字精确匹配 → ② 别名 → ③ 行号表 → ④ 把名字原样返回（至少还能走职能兜底）。
    /// </summary>
    public static string ResolveJob(uint jobId, string? name)
    {
        LastResolved = "未匹配";

        if (!string.IsNullOrWhiteSpace(name))
        {
            var n = name!.Trim();

            if (ByJob.ContainsKey(n))
            {
                LastResolved = "名字";
                return n;
            }

            if (Aliases.TryGetValue(n, out var alias) && ByJob.ContainsKey(alias))
            {
                LastResolved = "别名";
                return alias;
            }

            // 反向包含：客户端返回的名字里含有我们的 key（"木工" 对 "木工师" 这种）
            foreach (var key in ByJob.Keys)
            {
                if (key.Length >= 2 && n.Contains(key, StringComparison.Ordinal))
                {
                    LastResolved = "名字含key";
                    return key;
                }
            }
        }

        if (jobId != 0 && ByRowId.TryGetValue(jobId, out var byRow))
        {
            LastResolved = "行号";
            return byRow;
        }

        return (name ?? string.Empty).Trim();
    }

    /// <summary>
    /// 把职业名<b>点</b>进句子里（v0.18.51）。
    ///
    /// <para>例：安静看到你换成骑士 → "……又要站在最前面了吗。"
    /// 变成"骑士……又要站在最前面了吗。"；弱气变成"骑士……那个……会很危险吧……"。</para>
    ///
    /// <para>⚠️ <b>只给安静和弱气点名</b>：元气那一档的台词<b>本来就喊了职业名</b>
    /// （"白魔！治疗交给你啦！""武士！一刀两断！"），再套一层会变成
    /// "白魔法师白魔！治疗交给你啦！"这种怪句子；傲娇那一档一律以"哼"起头，
    /// 硬塞名字会把那股别扭劲儿冲掉。所以：**已经喊过的、以及不适合喊的，都不动**。</para>
    /// </summary>
    public static string Decorate(string line, NpcBrain.Persona persona, string? jobName)
    {
        if (string.IsNullOrWhiteSpace(jobName) || string.IsNullOrEmpty(line))
            return line;

        var n = jobName!.Trim();

        // 句子里已经提到这个职业了（元气那批就是这么写的），别重复。
        if (line.Contains(n, StringComparison.Ordinal))
            return line;

        return persona switch
        {
            // 安静那一档多半以"……"起头 —— 名字直接接上去就是"骑士……又要站在最前面了吗。"；
            // 少数句子是直陈（"盾牌很沉。我帮你记着后面。"），那就补一个停顿变成
            // "骑士……盾牌很沉。我帮你记着后面。"
            NpcBrain.Persona.安静 => line.StartsWith("……", StringComparison.Ordinal) ? n + line : n + "……" + line,

            // ⚠️ v0.18.52：弱气那一档现在**不再**统一加"那个"（用户点名：每句都"那个"不行）。
            // 这里只保留职业名 + 一个停顿，把犹豫交给台词本身的省略号 / 结巴去表达。
            // 例："骑士……盾好沉的样子……请、请小心……"
            NpcBrain.Persona.弱气 => n + "……" + line,

            _ => line,
        };
    }

    /// <summary>这一套人格的职业台词总条数（自检 / 面板显示用）。</summary>
    public static int CountFor(NpcBrain.Persona persona)
    {
        var n = 0;

        foreach (var byPersona in ByJob.Values)
            if (byPersona.TryGetValue(persona, out var lines)) n += lines.Length;

        foreach (var byPersona in ByRole.Values)
            if (byPersona.TryGetValue(persona, out var lines)) n += lines.Length;

        return n;
    }

    /// <summary>一共支持多少个职业（面板显示用）。</summary>
    public static int JobCount => ByJob.Count;
}
