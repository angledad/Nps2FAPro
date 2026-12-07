# -*- coding: utf-8 -*-
"""
二维码参考测试数据生成器（开发期工具，**不参与插件编译**）。

★ 为什么需要"外部参考数据" ★
本插件自写 QR 解码器（不引入第三方库）。如果只用"自己编码 → 自己解码"来验证，
一个两边都犯的错误会互相抵消，测试全绿而真机扫不出来。
所以这里用 **Python 的 `qrcode` 库**（一份与本实现完全无关的成熟实现）产出两类证据：

  ① **标准表的外部校验**（最强的证据，覆盖全部 160 个 版本×纠错级别 组合）
     - `rsblocks.txt`    : 每个版本 × 每个纠错级别的 RS 分块结构（块数 / 总码字 / 数据码字）
     - `alignment.txt`   : 每个版本的对齐图形中心坐标
     - `formatinfo.txt`  : 全部 32 个合法格式信息位串（BCH(15,5) 编码结果）
     - `versioninfo.txt` : 全部 34 个合法版本信息位串（BCH(18,6)，仅 v7+ 使用）
     这些是"照抄标准"最容易抄错的地方，逐元素与独立实现比对即可排除抄写错误。

  ② **端到端的图片用例**（覆盖整条链路：二值化 → 定位 → 采样 → 纠错 → 解码）
     - `cases.jsonl`  : 每个用例的 id / 文件 / 版本 / 纠错级别 / 掩码 / 期望字符串
     - `matrices.txt` : 部分用例的**真值模块矩阵**，用来单独钉住"采样"这一步
                        （解码错了究竟是采样错还是纠错/解码错，靠它一眼分开）

用法（需要隔离 venv，见文件末尾说明）：
    <venv>/Scripts/python.exe generate.py
"""

import io
import json
import os
from hashlib import sha1

import qrcode
import qrcode.base as qbase
import qrcode.util as qutil
from PIL import Image, ImageOps

OUT = os.path.dirname(os.path.abspath(__file__))

# 本库把纠错级别映射成 RS_BLOCK_TABLE 的行偏移；EC 常量是它的"历史顺序"，别照抄。
EC_LEVELS = [
    ("L", qrcode.constants.ERROR_CORRECT_L),
    ("M", qrcode.constants.ERROR_CORRECT_M),
    ("Q", qrcode.constants.ERROR_CORRECT_Q),
    ("H", qrcode.constants.ERROR_CORRECT_H),
]
EC_CODE = {name: qrcode.constants.ERROR_CORRECT_L if name == "L"
           else qrcode.constants.ERROR_CORRECT_M if name == "M"
           else qrcode.constants.ERROR_CORRECT_Q if name == "Q"
           else qrcode.constants.ERROR_CORRECT_H for name, _ in EC_LEVELS}


def w(rel, text):
    path = os.path.join(OUT, rel)
    with io.open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    return path


# ======================================================================
# ① 标准表
# ======================================================================

def dump_rsblocks():
    """160 行：版本<TAB>纠错级别<TAB>count,total,data;count,total,data;..."""
    lines = [
        "# 每个 版本×纠错级别 的 Reed-Solomon 分块结构（外部参考：Python qrcode.base.RS_BLOCK_TABLE）",
        "# 每行: version<TAB>ec<TAB>分块;分块;...   分块的三个数是 count,totalCodewords,dataCodewords",
    ]
    for v in range(1, 41):
        for name, code in EC_LEVELS:
            blocks = qbase.rs_blocks(v, code)
            # 合并相同的块（相邻同 (total,data) 折叠成 count）
            grouped = []
            for b in blocks:
                if grouped and grouped[-1][1] == b.total_count and grouped[-1][2] == b.data_count:
                    grouped[-1][0] += 1
                else:
                    grouped.append([1, b.total_count, b.data_count])
            spec = ";".join(f"{c},{t},{d}" for c, t, d in grouped)
            lines.append(f"{v}\t{name}\t{spec}")
    return w("rsblocks.txt", "\n".join(lines) + "\n")


def dump_alignment():
    lines = [
        "# 每个版本的对齐图形（alignment pattern）中心坐标（外部参考：Python qrcode.util.PATTERN_POSITION_TABLE）",
        "# 每行: version<TAB>坐标,坐标,...   v1 没有对齐图形，坐标列为空",
    ]
    for v in range(1, 41):
        pos = qutil.PATTERN_POSITION_TABLE[v - 1]
        lines.append(f"{v}\t{','.join(str(p) for p in pos)}")
    return w("alignment.txt", "\n".join(lines) + "\n")


def dump_formatinfo():
    lines = [
        "# 全部 32 个合法格式信息位串（5 位数据 = 纠错级别 2 位 << 3 | 掩码 3 位，经 BCH(15,5) 编码）",
        "# 外部参考：Python qrcode.util.BCH_type_info  位串从高位到低位，长度 15",
        "# 每行: ec<TAB>mask<TAB>bits",
    ]
    for name, _ in EC_LEVELS:
        for mask in range(8):
            # qrcode 库里的数据位顺序就是 (ec_bits << 3) | mask，取它的 2 位纠错编码值
            data = (EC_FORMAT_BITS[name] << 3) | mask
            bits = qutil.BCH_type_info(data)
            lines.append(f"{name}\t{mask}\t{bits:015b}")
    return w("formatinfo.txt", "\n".join(lines) + "\n")


# 格式信息里「纠错级别」那 2 位（与 RS 分块的行偏移**不是**一回事，符号等级也不一样）
EC_FORMAT_BITS = {"L": 0b01, "M": 0b00, "Q": 0b11, "H": 0b10}


def dump_versioninfo():
    lines = [
        "# 全部 34 个合法版本信息位串（6 位版本号，经 BCH(18,6) 编码；仅 v7+ 写入矩阵）",
        "# 外部参考：Python qrcode.util.BCH_type_number  位串从高位到低位，长度 18",
        "# 每行: version<TAB>bits",
    ]
    for v in range(7, 41):
        bits = qutil.BCH_type_number(v)
        lines.append(f"{v}\t{bits:018b}")
    return w("versioninfo.txt", "\n".join(lines) + "\n")


# ======================================================================
# ② 图片用例
# ======================================================================

def make(payload, ec="M", version=None, scale=3, border=4, mask=None):
    qr = qrcode.QRCode(
        version=version,
        error_correction=EC_CODE[ec],
        box_size=1,
        border=border,
        mask_pattern=mask,
    )
    qr.add_data(payload)
    qr.make(fit=(version is None))
    return qr


def matrix_of(qr):
    """去掉静默区的真值模块矩阵（True = 深色）。"""
    border = qr.border
    mat = qr.get_matrix()
    return [row[border:len(row) - border] for row in mat[border:len(mat) - border]]


def render(qr, scale, border):
    """按给定缩放重新渲染成 PIL 图像（qrcode 自带 make_image 不好控制 border）。"""
    mat = qr.get_matrix()
    h = len(mat)
    wd = len(mat[0])
    img = Image.new("1", (wd + 2 * border, h + 2 * border), 1)  # 1 = 白
    px = img.load()
    for y in range(h):
        for x in range(wd):
            if mat[y][x]:
                px[x + border, y + border] = 0
    if scale != 1:
        img = img.resize(((wd + 2 * border) * scale, (h + 2 * border) * scale), Image.NEAREST)
    return img.convert("L")


def solve_homography(src_pts, dst_pts):
    """
    解出把 src_pts 映射到 dst_pts 的单应矩阵（8 个未知数，高斯消元）。

    只在生成"透视畸变"参考图时用：PIL 的 Image.transform(PERSPECTIVE) 需要的是
    **目标像素 → 源像素**的映射，所以调用时把 (目标四边形, 原始矩形) 传进来。
    单独实现一份（而不是依赖 numpy）是为了让这个生成脚本保持零额外依赖。
    """
    m = [[0.0] * 9 for _ in range(8)]
    for i in range(4):
        u, v = src_pts[i]
        x, y = dst_pts[i]
        m[i * 2] = [u, v, 1, 0, 0, 0, -u * x, -v * x, x]
        m[i * 2 + 1] = [0, 0, 0, u, v, 1, -u * y, -v * y, y]

    for col in range(8):
        pivot = max(range(col, 8), key=lambda r: abs(m[r][col]))
        m[col], m[pivot] = m[pivot], m[col]
        inv = 1.0 / m[col][col]
        m[col] = [v * inv for v in m[col]]
        for r in range(8):
            if r == col:
                continue
            factor = m[r][col]
            if factor:
                m[r] = [a - factor * b for a, b in zip(m[r], m[col])]
    return tuple(m[i][8] for i in range(8))


def perspective(img, quad, out_size):
    """把 img 投到给定的四边形上（模拟"拍屏幕/拍纸面"的透视变形）。"""
    w, h = img.size
    corners = [(0, 0), (w, 0), (0, h), (w, h)]
    coeffs = solve_homography(quad, corners)      # 目标 → 源
    return img.transform(out_size, Image.PERSPECTIVE, coeffs, Image.BICUBIC, fillcolor=255)


CASES = []          # (id, 相对文件名, 期望文本, 矩阵是否落盘)
MATRICES = []       # (id, version, 矩阵行)
CODEPACKS = []      # (id, version, ec, 每块数据, 每块纠错, 交织流)

# 需要同时导出「真值码字」的用例：RS 纠错与解交织这两步只能靠真值码字来单元测试。
CODED_IDS = {"v01m", "v03m", "v05m", "v05h", "v07m", "v10m", "v40m"}


def reference_codewords(qr):
    """
    导出该二维码的 **每块数据码字 / 每块纠错码字 / 交织后的完整码字流**。

    ★ 为什么这三样是"真值"★
    它们全部由 Python 库的 `base.Polynomial`（一份独立的 RS 实现）算出来，
    本插件的 C# 实现与它没有任何共享代码。于是验证工程可以分两步钉死解码器里最难的两处：
      · **解交织**：把我的输出与这里的「每块数据/纠错」逐字节比；
      · **RS 纠错**：在这一块上人为打错 ≤ floor(ecLen/2) 个符号，看我的解码器能不能还原成这里的数据。
    没有这份真值，"纠错写错了"只能表现为"某些二维码解不出来"，与定位/采样错误混在一起。
    """
    import qrcode.base as qbase
    import qrcode.util as U

    buf = U.BitBuffer()
    for d in qr.data_list:
        buf.put(d.mode, 4)
        buf.put(len(d), U.length_in_bits(d.mode, qr.version))
        d.write(buf)

    blocks = qbase.rs_blocks(qr.version, qr.error_correction)
    limit = sum(b.data_count * 8 for b in blocks)
    assert len(buf) <= limit
    for _ in range(min(limit - len(buf), 4)):
        buf.put_bit(False)
    if len(buf) % 8:
        for _ in range(8 - len(buf) % 8):
            buf.put_bit(False)
    for i in range((limit - len(buf)) // 8):
        buf.put(U.PAD0 if i % 2 == 0 else U.PAD1, 8)

    dc_all, ec_all = [], []
    off = 0
    for b in blocks:
        n = b.data_count
        e = b.total_count - n
        cur = [0xFF & buf.buffer[off + i] for i in range(n)]
        off += n
        rs_poly = qbase.Polynomial([1], 0)
        for i in range(e):
            rs_poly = rs_poly * qbase.Polynomial([1, qbase.gexp(i)], 0)
        mod_poly = qbase.Polynomial(cur, len(rs_poly) - 1) % rs_poly
        shift = len(mod_poly) - e
        cur_ec = [mod_poly[i + shift] if (i + shift) >= 0 else 0 for i in range(e)]
        dc_all.append(cur)
        ec_all.append(cur_ec)

    inter = []
    for i in range(max(len(x) for x in dc_all)):
        for x in dc_all:
            if i < len(x):
                inter.append(x[i])
    for i in range(max(len(x) for x in ec_all)):
        for x in ec_all:
            if i < len(x):
                inter.append(x[i])

    assert sum(len(x) for x in dc_all) + sum(len(x) for x in ec_all) == sum(b.total_count for b in blocks), \
        "码字总数应等于该版本+级别的总码字数"
    return dc_all, ec_all, inter


def dump_codewords():
    lines = [
        "# 真值码字：每块的「数据码字」与「纠错码字」，以及交织后的完整码字流。",
        "# 外部参考：Python qrcode 库的 Polynomial 实现（与本插件没有任何共享代码）。",
        "# 格式:",
        "#   CASE<TAB>id<TAB>version<TAB>ec<TAB>块数",
        "#   D<TAB>块号<TAB>十六进制数据码字",
        "#   E<TAB>块号<TAB>十六进制纠错码字",
        "#   I<TAB>十六进制交织流（= 真正写进矩阵的码字顺序）",
    ]
    for cid, ver, ec, dc, ecb, inter in CODEPACKS:
        lines.append(f"CASE\t{cid}\t{ver}\t{ec}\t{len(dc)}")
        for i, blk in enumerate(dc):
            lines.append(f"D\t{i}\t{bytes(blk).hex()}")
        for i, blk in enumerate(ecb):
            lines.append(f"E\t{i}\t{bytes(blk).hex()}")
        lines.append(f"I\t{bytes(inter).hex()}")
    return w("codewords.txt", "\n".join(lines) + "\n")


def emit(cid, payload, ec="M", version=None, scale=3, border=4, mask=None,
         transform=None, save_matrix=True, canvas=None, filename=None, prepared=None,
         required=True):
    qr = make(payload, ec=ec, version=version, scale=scale, border=border, mask=mask)
    img = prepared if prepared is not None else render(qr, scale, border)

    if transform == "invert" and prepared is None:
        img = ImageOps.invert(img)
    elif transform in ("rot90", "rot180", "rot270") and prepared is None:
        img = img.rotate({"rot90": 90, "rot180": 180, "rot270": 270}[transform], expand=True)
    elif transform == "shrink" and prepared is None:
        wd, ht = img.size
        img = img.resize((max(1, int(wd * 0.55)), max(1, int(ht * 0.55))), Image.LANCZOS)

    if canvas is not None:
        # 模拟真实截屏：把二维码贴在一张更大的浅色画布上，并加一些"页面噪声"
        cw, ch = canvas
        pad = Image.new("L", (cw, ch), 246)
        from PIL import ImageDraw
        d = ImageDraw.Draw(pad)
        for i in range(6, ch - 30, 26):        # 假装是网页里的文字行
            d.rectangle([24, i, 24 + (cw - 120) * (i % 5 + 3) // 7, i + 10], fill=150)
        px, py = 61, 43
        pad.paste(img, (px, py))
        img = pad

    name = filename or (cid + (".jpg" if transform == "jpeg" else ".png"))
    path = os.path.join(OUT, name)
    if transform == "jpeg" and prepared is None:
        img.convert("RGB").save(path, "JPEG", quality=60)
    else:
        img.save(path)

    if save_matrix:
        MATRICES.append((cid, qr.version, matrix_of(qr)))

    if cid in CODED_IDS:
        dc, ecb, inter = reference_codewords(qr)
        CODEPACKS.append((cid, qr.version, ec, dc, ecb, inter))

    CASES.append({
        "id": cid,
        # required=False 表示"边界用例"：本实现**不保证**解得出来，但保证**绝不给出错误内容**。
        # 验证工程对这类用例断言"要么解对、要么如实失败并给出可读原因"。
        "required": required,
        "file": name,
        "text": payload,
        "version": qr.version,
        "ec": ec,
        "mask": qr.mask_pattern,
        "border": border,
        "sha1": sha1(open(path, "rb").read()).hexdigest(),
    })


def dump_csharp_ecc():
    """
    把 160 行分块表**直接生成成 C# 源文件**，而不是手抄。

    ★ 为什么生成而不是手抄 ★
    手抄 800 个数字必然有抄错的概率，而抄错的表现是「某个版本/纠错级别的二维码解不出来」——
    现象与「算法写错」完全一样，排查代价极高。从独立实现直接导出，等于把这一类错误在源头消灭。
    产物里会写明「本文件由 … 生成」，避免有人手改后被下一次生成覆盖。

    紧凑表示的依据（已实测 160 组合全部满足）：
      · 同一 (版本, 纠错级别) 内 **纠错码字数恒定**（= total - data）；
      · 分块种类**最多 2 种**（长块比短块恰好各多 1 个码字）。
    """
    rows = []
    for v in range(1, 41):
        cells = []
        for name, code in EC_LEVELS:
            blocks = qbase.rs_blocks(v, code)
            ecw = blocks[0].total_count - blocks[0].data_count
            grouped = []
            for b in blocks:
                if grouped and grouped[-1][1] == b.total_count and grouped[-1][2] == b.data_count:
                    grouped[-1][0] += 1
                else:
                    grouped.append([1, b.total_count, b.data_count])
            g1 = grouped[0]
            # count2 == 0 时 dataWords2 无意义 —— 写 0，别写成"和第一种一样"（那会让"校验这格"变成假失败）
            g2 = grouped[1] if len(grouped) > 1 else [0, g1[1], 0]
            assert len(grouped) <= 2 and all(b.total_count - b.data_count == ecw for b in blocks)
            cells.append(f"{ecw},{g1[0]},{g1[2]},{g2[0]},{g2[2]}")
        rows.append(f"        /* v{v:<2} */ " + ", ".join(cells) + ",")

    body = "\n".join(rows)
    src = f'''namespace Nps2FA;

/// <summary>
/// QR 码的 Reed-Solomon 分块结构表（ISO/IEC 18004 表 9）—— 40 版本 × 4 纠错级别 = 160 组。
///
/// ★★ 本文件由工具生成，请勿手工修改 ★★
/// 生成器：<c>tests/SelfTest/data/qr/generate.py</c>（其中的 <c>dump_csharp_ecc()</c>），
/// 数据源：Python <c>qrcode</c> 库的 <c>qrcode.base.RS_BLOCK_TABLE</c> —— 一份与本实现无关的独立实现。
/// 同时该脚本会把同一份数据写成 <c>tests/SelfTest/data/qr/rsblocks.txt</c>，
/// 验证工程里有一条断言逐元素比对两者，于是「抄错一个数字」这件事**不可能悄悄发生**。
///
/// ── 为什么要生成而不是照抄 ──────────────────────────────────────────────
/// 手抄 800 个数字必然有抄错的概率，而抄错的表现是「某个版本/纠错级别的二维码解不出来」，
/// 与「纠错算法写错」的现象完全一样，排查代价极高。从独立实现直接导出，把这类错误在源头消灭。
///
/// ── 每格 5 个数的含义 ───────────────────────────────────────────────────
/// <code>
///   ecCodewords  该级别下每块的纠错码字数（同一版本+级别内恒定）
///   count1       第一种分块的块数
///   dataWords1   第一种分块的数据码字数
///   count2       第二种分块的块数（0 = 只有一种分块）
///   dataWords2   第二种分块的数据码字数（count2 == 0 时写 0 —— 这一格无意义，不要当成"与第一种相同"）
/// 总码字数 = dataWords + ecCodewords
/// </code>
/// 两种分块长这样：长块恰好比短块各多 1 个数据码字与 1 个纠错码字。
///
/// 存储形态：一维数组，下标 = ((version - 1) * 4 + ecIndex) * 5，
/// 其中 ecIndex 固定为 0 = L、1 = M、2 = Q、3 = H（**与 <see cref="QrTables"/> 里的枚举同序**）。
/// </summary>
internal static class QrEccTable
{{
    /// <summary>每格 5 个数（见类注释）。每个版本占一行，行内顺序 L / M / Q / H。</summary>
    private static readonly short[] Table =
    {{
{body}
    }};

    /// <summary>取某一格。参数越界时返回 <c>null</c>（调用方据此判定「不支持的版本/级别」）。</summary>
    public static (int EcCodewords, int Count1, int DataWords1, int Count2, int DataWords2)? Get(int version, int ecIndex)
    {{
        if (version < 1 || version > 40 || ecIndex < 0 || ecIndex > 3) return null;
        int at = ((version - 1) * 4 + ecIndex) * 5;
        return (Table[at], Table[at + 1], Table[at + 2], Table[at + 3], Table[at + 4]);
    }}

    /// <summary>表里最大的一格下标（供断言检查表的长度自洽）。</summary>
    public const int CellCount = 160;
}}
'''
    path = os.path.join(os.path.dirname(OUT), "..", "..", "..", "src", "QrEccTable.cs")
    path = os.path.normpath(path)
    with io.open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(src)
    return path


def main():
    # ---- ① 标准表（外部参考，覆盖全部 160 个 版本×纠错级别） ----
    dump_rsblocks()
    dump_alignment()
    dump_formatinfo()
    dump_versioninfo()
    print("C# 分块表:", dump_csharp_ecc())

    # ---- ② 图片用例 ----
    # ---- 版本扫描（纠错级别 M）：把整条链路在 1..10 上打穿 ----
    for v in range(1, 11):
        # 造一个刚好能塞进这个版本、又能被识别为字母数字模式的载荷
        n = 1
        for cand in range(600, 0, -1):
            try:
                make("A" * cand, ec="M", version=v)
                n = cand
                break
            except Exception:
                continue
        emit(f"v{v:02d}m", "A" * n, ec="M", version=v, save_matrix=True)

    # ---- 四种纠错级别（同一版本 v5） ----
    for name in ("L", "Q", "H"):
        n = 1
        for cand in range(400, 0, -1):
            try:
                make("B" * cand, ec=name, version=5)
                n = cand
                break
            except Exception:
                continue
        emit(f"v05{name.lower()}", "B" * n, ec=name, version=5)

    # ---- 大版本：确认分块表在高版本段也对 ----
    for v in (15, 20, 25, 40):
        n = 1
        for cand in range(3000, 0, -1):
            try:
                make("C" * cand, ec="M", version=v)
                n = cand
                break
            except Exception:
                continue
        emit(f"v{v:02d}m", "C" * n, ec="M", version=v, scale=2,
             save_matrix=(v == 40))  # 大版本只留 v40 的矩阵（其余体积太大）

    # ---- 载荷类型 ----
    emit("numeric", "12345678901234567890123456789012345678901234567890", ec="M", version=2)
    emit("alnum", "HELLO WORLD 1234 $%*+-./:", ec="M", version=2)
    emit("utf8", "中文别名·测试✓", ec="M")
    emit("otpauth_github", "otpauth://totp/GitHub:alice@example.com"
                           "?secret=JBSWY3DPEHPK3PXP&issuer=GitHub&algorithm=SHA1"
                           "&digits=6&period=30", ec="M")
    emit("otpauth_steam", "otpauth://steam/Steam:steamuser?secret=JBSWY3DPEHPK3PXP"
                          "&issuer=Steam", ec="M")
    emit("secret_only", "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP", ec="M")

    # ---- 缩放 / 静默区 / 旋转 / 反色 / JPEG / 缩小 ----
    emit("scale1", "A" * 20, ec="M", version=1, scale=1)
    emit("scale8", "A" * 20, ec="M", version=1, scale=8)
    emit("tight_border", "A" * 40, ec="M", version=3, border=1)
    emit("rot90", "A" * 40, ec="M", version=3, transform="rot90")
    emit("rot180", "A" * 40, ec="M", version=3, transform="rot180")
    emit("rot270", "A" * 40, ec="M", version=3, transform="rot270")
    emit("invert", "A" * 40, ec="M", version=3, transform="invert")
    emit("jpeg60", "A" * 40, ec="M", version=3, transform="jpeg")
    emit("shrink", "A" * 40, ec="M", version=3, transform="shrink")

    # ---- 真实截屏的样子：大画布 + 页面噪声 + 偏移放置 ----
    emit("screenshot", "otpauth://totp/GitHub:bob?secret=JBSWY3DPEHPK3PXP&issuer=GitHub",
         ec="M", version=6, scale=4, canvas=(760, 520))

    # ---- 透视畸变：模拟「用手机拍屏幕 / 拍打印出来的二维码」 ----
    # ★ 这一组是**对齐图形 + 单应变换**那条路径唯一的判别依据 ★
    # 三个定位图形中心的仿射只能表达"旋转 + 缩放 + 错切"，表达不了透视（近大远小）。
    # 少了对齐图形补的第四个点，这类图在靠近右下角的地方会累积采样误差、最后纠错失败。
    # v5：otpauth 链接是**字节模式**（65 字节 = 520 位），v3 的 352 位装不下 —— 版本要按载荷选。
    for cid, payload, ec, ver, scale, quad, out in [
        ("perspective_mild", "otpauth://totp/GitHub:carol?secret=JBSWY3DPEHPK3PXP&issuer=GitHub",
         "M", 5, 4, [(74, 28), (262, 50), (42, 288), (296, 262)], (330, 320)),
        ("perspective_strong", "A" * 40, "M", 5, 4,
         [(92, 20), (290, 72), (34, 302), (324, 238)], (350, 330)),
    ]:
        qr = make(payload, ec=ec, version=ver)
        base = render(qr, scale, 6)
        emit(cid, payload, ec=ec, version=ver, scale=scale, required=False,
             filename=cid + ".png", prepared=perspective(base, quad, out))

    # ---- 掩码覆盖（8 种掩码各来一个，v2 同时钉住采样与去掩码） ----
    for m in range(8):
        emit(f"mask{m}", "MASK PATTERN TEST 0123456789", ec="Q", version=3, mask=m)

    w("cases.jsonl", "\n".join(json.dumps(c, ensure_ascii=False) for c in CASES) + "\n")
    dump_codewords()

    lines = ["# 真值模块矩阵（True/1 = 深色），不含静默区。用于单独钉住「采样」这一步。",
             "# 格式: id<TAB>version<TAB>size, 随后 size 行 0/1"]
    for cid, ver, mat in MATRICES:
        lines.append(f"{cid}\t{ver}\t{len(mat)}")
        lines.extend("".join("1" if c else "0" for c in row) for row in mat)
    w("matrices.txt", "\n".join(lines) + "\n")

    print(f"用例数      : {len(CASES)}")
    print(f"矩阵数      : {len(MATRICES)}")
    print(f"平均版本    : {sum(c['version'] for c in CASES) / len(CASES):.1f}")
    print(f"覆盖版本    : {sorted({c['version'] for c in CASES})}")
    print(f"覆盖纠错级别: {sorted({c['ec'] for c in CASES})}")


if __name__ == "__main__":
    main()
