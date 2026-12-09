namespace Posegraph.Lighting;

/// <summary>一张遮罩片：显示名（中文原文，界面上翻译）、分组、游戏里的贴图路径。</summary>
public sealed record GoboPreset(string Name, string Group, string Path);

/// <summary>
/// 遮罩片（gobo）：给聚光 / 面光挂一张贴图，光透过它投出图案（窗框、彩绘玻璃、树影）。
/// 游戏地图里的场景灯本来就能带这样一张贴图（场景布置 LGB / SGB 里灯的 TexturePath），这里只用游戏自带的贴图。
/// 这份清单是扫游戏数据（各地图的 LGB、房屋家具的 SGB 里所有灯的 TexturePath，共 119 张，都是普通 2D 贴图）后挑的，
/// 名字是我们自己按图案起的；来源写在注释里（地图名 / 家具名，国服数据）。
/// 点光不投图案（游戏只给聚光、面光用），界面上只给这两种灯显示。
/// </summary>
public static class Gobos
{
    public static readonly GoboPreset[] All =
    [
        // 窗户
        new("十字窗", "窗户", "bgcommon/hou/indoor/general/1152/texture/fun_b0_m1152_0b_i.tex"),        // 家具：奇妙门窗
        new("柔光十字窗", "窗户", "bgcommon/hou/indoor/general/1267/texture/fun_b0_m1267_0d_i.tex"),    // 家具：魔法景观
        new("方格窗", "窗户", "bg/ex5/02_ykt_y6/evt/y6e3/texture/y6e3_00_wind1_i.tex"),                // 航船甲板
        new("一排小窗", "窗户", "bg/ex2/02_est_e3/evt/e3e7/texture/e3e7_a0_win03_i.tex"),              // 归燕馆
        new("纸窗", "窗户", "bgcommon/hou/indoor/general/0702/texture/fun_b0_m0702_0a_i.tex"),          // 家具：仿制纸窗
        new("和风格窗", "窗户", "bgcommon/hou/indoor/general/1459/texture/fun_b0_m1459_i.tex"),          // 家具：东洋书院窗
        new("长窗", "窗户", "bgcommon/hou/dyna/s1h0/wid/0001/texture/s1h0_c_wid0001_i.tex"),            // 海雾村房屋的窗
        new("竖条百叶", "窗户", "bg/ffxiv/wil_w1/fld/w1f3/texture/w1f3_t1_lits1a_i.tex"),               // 东萨纳兰
        new("半圆拱窗", "窗户", "bgcommon/hou/indoor/general/1131/texture/fun_b0_m1131_0b_i.tex"),      // 家具：简易拱窗
        new("哥特拱窗", "窗户", "bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a1_lmk03_i.tex"),               // 宇宙宫
        new("尖拱格窗", "窗户", "bg/ffxiv/fst_f1/twn/common/texture/_f1t0_ia1_win4_i.tex"),            // 格里达尼亚新街
        new("菱格花窗", "窗户", "bg/ffxiv/lak_l1/evt/l1e1/texture/l1e1_a1_wind1_i.tex"),               // 石之家
        new("米字窗", "窗户", "bg/ex2/01_gyr_g3/dun/g3d1/texture/g3d1_a1_stc01_i.tex"),                 // 帝国白山堡
        new("几何花窗", "窗户", "bg/ex5/05_zon_z6/evt/z6e1/texture/z6e1_b1_gls01_i.tex"),              // 朱诺下层
        new("扇形窗", "窗户", "bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a1_lmk01_i.tex"),                 // 宇宙宫
        new("扇贝窗", "窗户", "bg/ffxiv/fst_f1/evt/f1e4/texture/f1e4_00_wind2_i.tex"),                  // 神勇队司令室

        // 彩绘玻璃（带颜色：灯本身用白光最能看出贴图的颜色）
        new("圆形彩绘玻璃", "彩绘玻璃", "bgcommon/hou/indoor/general/1133/texture/fun_b0_m1133_0b_i.tex"),  // 家具：仿制圆形彩绘玻璃窗
        new("樱花圆窗", "彩绘玻璃", "bgcommon/hou/indoor/general/1215/texture/fun_b0_m1215_0c_i.tex"),      // 家具：东方彩绘玻璃窗
        new("彩绘玻璃长窗", "彩绘玻璃", "bgcommon/hou/indoor/general/0806/texture/fun_b0_m0806_0a_i.tex"),  // 家具：仿制小彩绘玻璃窗
        new("蓝色彩窗", "彩绘玻璃", "bg/ex5/01_xkt_x6/dun/x6d5/texture/x6d5_a3_emv01_i.tex"),              // 迷途鬼区
        new("孔雀彩窗", "彩绘玻璃", "bg/ffxiv/fst_f1/dun/f1d2/texture/f1d2_a3_stgr1_i.tex"),               // 静语庄园
        new("曼陀罗", "彩绘玻璃", "bg/ex4/04_uvs_u5/fld/u5fb/texture/u5fb_a0_lit01_i.tex"),                // 尽头的终点

        // 光斑和氛围
        new("斜射光条", "光斑", "bg/ex2/03_ocn_o3/evt/o3e1/texture/o3e1_00_wind1_i.tex"),               // 惨境号
        new("帘窗光束", "光斑", "bgcommon/hou/indoor/general/1258/texture/fun_b0_m1258_0c_i.tex"),       // 家具：仿制帘窗
        new("云影", "光斑", "bg/ex1/05_zon_z2/rad/z2r1/texture/z2r1_a0_lsf01_i.tex"),                   // 魔航船虚无方舟
        new("林间光斑", "光斑", "bg/ex3/01_nvt_n4/fld/n4f5/texture/n4f5_v1_xxx00_i.tex"),              // 拉凯提卡大森林
        new("光点阵", "光斑", "bg/ex3/01_nvt_n4/twn/n4t2/texture/n4t2_a0_lite1_d.tex"),                 // 游末邦
        new("散景光斑", "光斑", "bg/ex5/02_ykt_y6/evt/y6e1/texture/y6e1_x1_lig01_i.tex"),              // 金凰大堂
        new("星光", "光斑", "bg/ex5/07_mid_m6/dun/m6d1/texture/m6d1_a1_msk01_d.tex"),                   // 商客奇谭
        new("柔光圆斑", "光斑", "bg/ex4/04_uvs_u5/fld/u5fb/texture/u5fb_a0_lit02_i.tex"),              // 尽头的终点
        new("硬边圆斑", "光斑", "bg/ex4/04_uvs_u5/fld/u5f1/texture/u5f1_v1_lig01_i.tex"),              // 叹息海
        new("柔边方形", "光斑", "bg/ex4/05_zon_z5/rad/z5r1/texture/z5r1_a4_mask1_d.tex"),              // 灿烂神域阿格莱亚
        new("人影", "光斑", "bg/ex5/01_xkt_x6/dun/x6d6/texture/x6d6_a2_lsm01_i.tex"),                   // 玉韦亚瓦塔
        new("水波焦散", "光斑", "common/graphics/texture/-caustics02.tex"),                            // 游戏水面焦散（可平铺，不是灯贴图：自己做贴图挂上去）
    ];

    public static readonly string[] Groups = ["窗户", "彩绘玻璃", "光斑"];

    /// <summary>
    /// 扫出来的其余游戏灯贴图（上面没挑进去的，按路径排）：遮罩片窗口「更多游戏贴图」里给喜欢翻的人。
    /// Source 是用到它的地图 / 家具（国服数据里的中文名，只在悬停提示里显示）。
    /// </summary>
    public static readonly (string Path, string Source)[] More =
    [
        ("bg/ex1/01_roc_r2/dun/r2d2/texture/r2d2_a1_msk01_i.tex", "伊修加德教皇厅"),
        ("bg/ex1/01_roc_r2/dun/r2d2/texture/r2d2_a2_msk01_i.tex", "伊修加德教皇厅"),
        ("bg/ex1/01_roc_r2/evt/r2e3/texture/r2e3_a1_lmsk1_i.tex", "神殿骑士团总骑士长室、作战会议室"),
        ("bg/ex1/01_roc_r2/twn/common/texture/r2t0_i2_kage1_d.tex", "九霄云舍"),
        ("bg/ex1/01_roc_r2/twn/common/texture/r2t0_i2_kage2_d.tex", "九霄云舍"),
        ("bg/ex1/02_dra_d2/dun/d2d3/texture/d2d3_a0_stc03_i.tex", "迦巴勒幻想图书馆"),
        ("bg/ex1/02_dra_d2/dun/d2d5/texture/d2d5_a0_msk01_i.tex", "颠倒塔"),
        ("bg/ex1/03_abr_a2/fld/a2fe/texture/a2fe_a1_shdw1_i.tex", "抑制绝境P1T6"),
        ("bg/ex2/02_est_e3/evt/e3e1/texture/e3e1_a1_mado1_i.tex", "乌尔达哈商会馆接待室"),
        ("bg/ex2/02_est_e3/evt/e3e7/texture/e3e7_a0_win01_i.tex", "归燕馆"),
        ("bg/ex2/02_est_e3/evt/e3e7/texture/e3e7_a0_win02_i.tex", "归燕馆"),
        ("bg/ex2/02_est_e3/fld/e3f3/texture/e3f3_f1_win01_i.tex", "太阳神草原"),
        ("bg/ex2/05_zon_z3/rad/z3r1/texture/z3r1_a3_sky01_i.tex", "失落之都拉巴纳斯塔"),
        ("bg/ex2/05_zon_z3/rad/z3r3/texture/z3r3_a5_msk01_d.tex", "乐欲之所瓯博讷修道院"),
        ("bg/ex3/01_nvt_n4/dun/n4d3/texture/n4d3_a0_lsf01_i.tex", "奇坦那神影洞"),
        ("bg/ex3/01_nvt_n4/dun/n4d4/texture/n4d4_a2_lsf01_i.tex", "马利卡大井"),
        ("bg/ex3/01_nvt_n4/dun/n4d4/texture/n4d4_a2_lsf02_i.tex", "马利卡大井"),
        ("bg/ex3/01_nvt_n4/dun/n4d8/texture/n4d8_a3_gla01_i.tex", "阿尼德罗学院"),
        ("bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a1_lmk02_i.tex", "宇宙宫、如梦宫殿"),
        ("bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a1_lmk04_i.tex", "宇宙宫、如梦宫殿"),
        ("bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a3_lmk01_i.tex", "宇宙宫、如梦宫殿"),
        ("bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a3_lmk02_i.tex", "宇宙宫、如梦宫殿"),
        ("bg/ex3/01_nvt_n4/dun/n4d9/texture/n4d9_a3_lmk03_i.tex", "宇宙宫、如梦宫殿"),
        ("bg/ex3/01_nvt_n4/fld/n4f1/texture/n4f1_a2_win01_i.tex", "雷克兰德"),
        ("bg/ex3/01_nvt_n4/fld/n4f1/texture/n4f1_r3_gls01_d.tex", "雷克兰德"),
        ("bg/ex3/01_nvt_n4/fld/n4f4/texture/n4f4_x1_win01_i.tex", "伊尔美格"),
        ("bg/ex3/01_nvt_n4/fld/n4fa/texture/n4fa_b1_lig01_i.tex", "妖灵王舞场"),
        ("bg/ex3/01_nvt_n4/fld/n4fa/texture/n4fa_b1_lig02_i.tex", "妖灵王舞场"),
        ("bg/ex3/01_nvt_n4/fld/n4fa/texture/n4fa_b1_lig03_i.tex", "妖灵王舞场"),
        ("bg/ex3/01_nvt_n4/goe/n4g2/texture/_n4g2_a0_lig01_d.tex", "伊甸甲板"),
        ("bg/ex3/01_nvt_n4/goe/n4ga/texture/n4ga_a0_lite1_d.tex", "拉克汕城"),
        ("bg/ex3/01_nvt_n4/twn/n4t2/texture/n4t2_a0_lite2_d.tex", "游末邦"),
        ("bg/ex3/01_nvt_n4/twn/n4t2/texture/n4t2_a0_lite3_d.tex", "游末邦"),
        ("bg/ex4/01_nvt_n5/rad/n5r2/texture/_n5r2_a0_sdow1_d.tex", "万魔殿边境水道"),
        ("bg/ex4/01_nvt_n5/rad/n5r4/texture/n5r4_a1_win01_i.tex", "万魔殿边境下层、边境之狱深层"),
        ("bg/ex4/01_nvt_n5/rad/n5r6/texture/n5r6_a1_all01_i.tex", "寄生生物隔离层"),
        ("bg/ex4/02_mid_m5/dun/m5d4/texture/m5d4_a3_wat01_i.tex", "阿尔扎达尔海底遗迹群"),
        ("bg/ex4/04_uvs_u5/dun/u5d1/texture/u5d1_a2_emv06_d.tex", "末世终迹"),
        ("bg/ex4/04_uvs_u5/fld/u5fa/texture/u5fa_a0_lit01_i.tex", "月球深处"),
        ("bg/ex4/05_zon_z5/dun/z5d1/texture/z5d1_a2_lsf02_d.tex", "特罗亚宫廷"),
        ("bg/ex4/05_zon_z5/dun/z5d1/texture/z5d1_a2_lsf03_d.tex", "特罗亚宫廷"),
        ("bg/ex4/05_zon_z5/dun/z5d1/texture/z5d1_u3_lsf03_d.tex", "特罗亚宫廷"),
        ("bg/ex5/01_xkt_x6/dun/x6d2/texture/x6d2_u0_lsm01_i.tex", "创生设施"),
        ("bg/ex5/01_xkt_x6/dun/x6d8/texture/x6d8_a1_lsf01_d.tex", "中央终端"),
        ("bg/ex5/06_nvt_n6/cnt/n6c1/texture/n6c1_a0_lig01_d.tex", "朝圣交错路"),
        ("bg/ex5/06_nvt_n6/cnt/n6c1/texture/n6c1_a0_lig02_d.tex", "朝圣交错路"),
        ("bg/ex5/06_nvt_n6/cnt/n6c1/texture/n6c1_a0_lig03_d.tex", "朝圣交错路"),
        ("bg/ex5/06_nvt_n6/cnt/n6c1/texture/n6c1_a0_lig04_d.tex", "朝圣交错路"),
        ("bg/ex5/06_nvt_n6/cnt/n6c3/texture/n6c3_a0_lsf14_d.tex", "朝圣交错路"),
        ("bg/ffxiv/fst_f1/evt/f1e4/texture/f1e4_00_wind1_i.tex", "神勇队司令室"),
        ("bg/ffxiv/fst_f1/evt/f1e6/texture/f1e6_a0_wall1_i.tex", "十二神大圣堂"),
        ("bg/ffxiv/fst_f1/evt/f1e6/texture/f1e6_a1_win01_i.tex", "十二神大圣堂"),
        ("bg/ffxiv/fst_f1/evt/f1e6/texture/f1e6_a1_win02_i.tex", "十二神大圣堂"),
        ("bg/ffxiv/fst_f1/evt/f1e6/texture/f1e6_a3_wall3_i.tex", "十二神大圣堂"),
        ("bg/ffxiv/fst_f1/evt/f1e6/texture/f1e6_a4_wall3_i.tex", "十二神大圣堂"),
        ("bg/ffxiv/fst_f1/ind/common/texture/f1i0_i_ent0000_0a_i.tex", "百合岭大厅"),
        ("bg/ffxiv/fst_f1/twn/f1tg/texture/f1tg_a1_lmask1_i.tex", "双蛇党军营"),
        ("bg/ffxiv/fst_f1/twn/f1ti/texture/f1ti_00_wdmt2_i.tex", "栖木旅馆"),
        ("bg/ffxiv/lak_l1/rad/l1r1/texture/l1r1_a1_ent3_i.tex", "古代人迷宫"),
        ("bg/ffxiv/lak_l1/rad/l1r1/texture/l1r1_a1_wind1_i.tex", "古代人迷宫"),
        ("bg/ffxiv/roc_r1/fld/r1fz/texture/r1fz_b1_lmk01_i.tex", "诗想空间"),
        ("bg/ffxiv/sea_s1/evt/s1e4/texture/s1e4_a0_wind1_i.tex", "提督室"),
        ("bg/ffxiv/sea_s1/ind/common/texture/s1i0_i_ent0000_0a_i.tex", "中桅塔大厅"),
        ("bg/ffxiv/sea_s1/twn/s1ti/texture/s1ti_m0_wind1_i.tex", "后桅旅店、黑涡团军营"),
        ("bg/ffxiv/sea_s1/twn/s1ti/texture/s1ti_m0_wind2_i.tex", "后桅旅店"),
        ("bg/ffxiv/wil_w1/twn/w1tg/texture/w1tg_a0_mtwd1_i.tex", "恒辉队军营"),
        ("bg/ffxiv/wil_w1/twn/w1ti/texture/w1ti_m0_mtwd1_i.tex", "沙钟旅亭"),
        ("bgcommon/hou/dyna/e1h0/wid/0001/texture/e1h0_c_wid0001_i.tex", "白银乡私人小屋、白银乡私人公馆"),
        ("bgcommon/hou/dyna/f1h0/wid/0001/texture/f1h0_c_wid0001_i.tex", "薰衣草苗圃私人小屋、薰衣草苗圃私人公馆"),
        ("bgcommon/hou/dyna/r1h0/wid/0001/texture/r1h0_c_wid0001_i.tex", "穹顶皓天私人小屋、穹顶皓天私人公馆"),
        ("bgcommon/hou/dyna/w1h0/wid/0001/texture/w1h0_c_wid0001_i.tex", "高脚孤丘私人小屋、高脚孤丘私人公馆"),
        ("bgcommon/hou/indoor/general/0538/texture/fun_b0_m0538_0a_i.tex", "仿制方窗"),
        ("bgcommon/hou/indoor/general/0591/texture/fun_b0_m0591_0a_i.tex", "仿制彩绘玻璃窗"),
        ("bgcommon/hou/indoor/general/0727/texture/fun_b0_m0727_0d_i.tex", "仿制百叶窗"),
        ("bgcommon/hou/indoor/general/0752/texture/fun_b0_m0752_0c_i.tex", "仿制小窗"),
        ("bgcommon/hou/indoor/general/0851/texture/fun_b0_m0851_0c_i.tex", "仿制长方窗"),
        ("bgcommon/hou/indoor/general/0952/texture/fun_b0_m0952_0c_i.tex", "三角斜窗墙"),
        ("bgcommon/hou/indoor/general/0954/texture/fun_b0_m0954_0d_i.tex", "破碎拱窗"),
        ("bgcommon/hou/indoor/general/1092/texture/fun_b0_m1092_0b_i.tex", "仿制木屋阁楼天窗"),
        ("bgcommon/hou/indoor/general/1156/texture/fun_b0_m1156_0b_i.tex", "仿制雪峰方窗"),
        ("bgcommon/hou/indoor/general/1253/texture/fun_b0_m1253_0b_i.tex", "仿制月光窗"),
        ("bgcommon/hou/indoor/general/1371/texture/fun_b0_m1371_i.tex", "东方装饰门窗"),
        ("bgcommon/hou/indoor/general/1372/texture/fun_b0_m1372_0f_i.tex", "魔法景观：日落天穹"),
        ("bgcommon/hou/indoor/general/1441/texture/fun_b0_m1441_0c_i.tex", "旧化的舷窗"),
        ("bgcommon/hou/indoor/general/1542/texture/fun_b0_m1542_i.tex", "梦羽彩绘玻璃窗"),
        ("bgcommon/hou/indoor/general/1563/texture/fun_b0_m1563_i.tex", "仿制宇宙窗"),
    ];

    /// <summary>按路径找清单里的遮罩片；手填的路径、自定义图片、「更多」里的为 null。</summary>
    public static GoboPreset? Find(string? path) => path is null ? null : All.FirstOrDefault(g => g.Path == path);

    /// <summary>遮罩片在界面上的名字：清单里的用起的名，自定义图片用文件名，其他用贴图文件名。</summary>
    public static string DisplayName(string gobo)
        => Find(gobo) is { } known ? Loc.T(known.Name)
           : CustomGobos.IsCustom(gobo) ? System.IO.Path.GetFileNameWithoutExtension(CustomGobos.NameOf(gobo))
           : System.IO.Path.GetFileNameWithoutExtension(gobo);
}
