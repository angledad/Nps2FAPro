using System;
using System.Collections.Generic;

namespace Nps2FA;

/// <summary>
/// 二维码用的 <b>Reed-Solomon 纠错</b>（GF(256)，本原多项式见 <see cref="QrTables"/>）。
///
/// ★ 为什么纠错这一块不能省 ★
/// 二维码之所以"脏一点、缺一块也还能扫"，全靠这一层。反过来说，如果只实现到"读出码字"，
/// 那么任何一处采样误差都会让整张码报废 —— 而采样误差是**必然存在**的
/// （JPEG 压缩、屏幕缩放、抗锯齿都会让个别模块的中心像素颜色偏移）。
/// 没有纠错，"扫码"就会变成"必须在完美条件下才能用"。
///
/// ── 算法（Berlekamp-Massey + Chien + Forney）────────────────────────────
/// <code>
///   ① 伴随式   S_j = R(α^j)，j = 0..ecLen-1；全零 ⇒ 没有错，直接返回
///   ② BM       解出错误定位多项式 Λ(x) = Π(1 - X_i·x)
///   ③ Chien    遍历所有位置找 Λ 的根 ⇒ 错误位置（同时能判"错得太多"）
///   ④ Forney   误差幅值 Y_i = Ω(X_i⁻¹) / Λ_i(X_i⁻¹)
///   ⑤ 复核     把修正后的码字重新算一遍伴随式，必须全零 —— 不为零说明这次纠错本身就是错的
/// </code>
///
/// ★ 第 ⑤ 步为什么必须有 ★
/// RS 纠错有一个危险的性质：**错得超过能力时，它不会说"我不知道"，而是会"自信地"给出一个
/// 离得最近、但完全错误的码字**。若不复核，下游拿到的就是一段看似合法、实则无意义的字节，
/// 最终表现成"扫出来一个莫名其妙的字符串"。复核伴随式是拦住它的最后一道闸。
///
/// ★ 位序约定（全文件唯一一处需要记住的东西）★
/// 把 <c>data ++ ecc</c> 看作"低次在前"？不 —— 这里把它看作**高次在前**的多项式：
/// <c>msg[0]</c> 是最高次项系数。于是"数组下标 i"对应幂次 <c>e = n-1-i</c>，
/// 错误定位数 X = α^e。伴随式、Chien、Forney 三处必须用同一套约定，
/// 搞混的表现是"能定位到错误位置但改出来的值是错的"，最后仍由第 ⑤ 步拦住。
/// </summary>
internal static class ReedSolomon
{
    /// <summary>
    /// 就地纠正 <paramref name="data"/>（<paramref name="ecc"/> 作为校验部分参与计算，本身不改）。
    /// 返回 <c>false</c> = 纠不过来（错误数超过容量，或结果无法通过复核）。
    ///
    /// ⚠️ 返回 <c>false</c> 时 <paramref name="data"/> **可能已被部分修改** ——
    /// 调用方在失败时不要继续使用它（本插件在失败时直接放弃这张码）。
    /// </summary>
    public static bool Correct(byte[] data, byte[] ecc)
    {
        int ecLen = ecc.Length;
        if (ecLen <= 0) return false;

        int n = data.Length + ecLen;
        var msg = new byte[n];
        Array.Copy(data, 0, msg, 0, data.Length);
        Array.Copy(ecc, 0, msg, data.Length, ecLen);

        // ① 伴随式
        var synd = new byte[ecLen];
        bool anyError = false;
        for (int j = 0; j < ecLen; j++)
        {
            byte x = QrTables.GfAlphaPow(j);
            byte y = 0;
            for (int i = 0; i < n; i++) y = (byte)(QrTables.GfMul(y, x) ^ msg[i]);
            synd[j] = y;
            if (y != 0) anyError = true;
        }
        if (!anyError) return true;

        // ② Berlekamp-Massey：解错误定位多项式
        var lambda = new byte[ecLen + 1];
        var prev = new byte[ecLen + 1];
        lambda[0] = 1;
        prev[0] = 1;
        int degree = 0, shift = 1;
        byte prevDiscrepancy = 1;

        for (int step = 0; step < ecLen; step++)
        {
            byte d = synd[step];
            for (int i = 1; i <= degree; i++) d ^= QrTables.GfMul(lambda[i], synd[step - i]);

            if (d == 0) { shift++; continue; }

            if (2 * degree <= step)
            {
                var saved = (byte[])lambda.Clone();
                byte coef = QrTables.GfDiv(d, prevDiscrepancy);
                for (int i = 0; i + shift <= ecLen; i++)
                    lambda[i + shift] ^= QrTables.GfMul(coef, prev[i]);
                degree = step + 1 - degree;
                prev = saved;
                prevDiscrepancy = d;
                shift = 1;
            }
            else
            {
                byte coef = QrTables.GfDiv(d, prevDiscrepancy);
                for (int i = 0; i + shift <= ecLen; i++)
                    lambda[i + shift] ^= QrTables.GfMul(coef, prev[i]);
                shift++;
            }
        }

        if (degree == 0 || 2 * degree > ecLen) return false;

        // ③ Chien：遍历幂次找 Λ 的根
        var errorIndex = new List<int>(degree);   // 数组下标
        var locators = new List<byte>(degree);    // X = α^e

        for (int e = 0; e < n; e++)
        {
            byte xinv = QrTables.GfAlphaPow(-e);
            byte v = 0;
            for (int i = degree; i >= 0; i--) v = (byte)(QrTables.GfMul(v, xinv) ^ lambda[i]);
            if (v == 0)
            {
                errorIndex.Add(n - 1 - e);
                locators.Add(QrTables.GfAlphaPow(e));
            }
        }
        if (errorIndex.Count != degree) return false;   // 根的数量与次数不符 ⇒ 不可信

        // ④ Forney：Ω(x) = S(x)·Λ(x) mod x^ecLen，再算幅值
        var omega = new byte[ecLen];
        for (int a = 0; a < ecLen; a++)
        {
            if (synd[a] == 0) continue;
            for (int b = 0; b <= degree && a + b < ecLen; b++)
                omega[a + b] ^= QrTables.GfMul(synd[a], lambda[b]);
        }

        for (int i = 0; i < locators.Count; i++)
        {
            byte x = locators[i];
            byte xinv = QrTables.GfDiv(1, x);

            byte om = 0;
            for (int k = ecLen - 1; k >= 0; k--) om = (byte)(QrTables.GfMul(om, xinv) ^ omega[k]);

            // Λ_i(x) = Λ(x) / (1 - X_i·x) 在 x = X_i⁻¹ 处的值
            byte den = 1;
            for (int j = 0; j < locators.Count; j++)
            {
                if (j == i) continue;
                den = QrTables.GfMul(den, (byte)(1 ^ QrTables.GfMul(locators[j], xinv)));
            }
            if (den == 0) return false;

            msg[errorIndex[i]] ^= QrTables.GfDiv(om, den);
        }

        // ⑤ 复核：修正后的码字必须让所有伴随式归零
        for (int j = 0; j < ecLen; j++)
        {
            byte x = QrTables.GfAlphaPow(j);
            byte y = 0;
            for (int i = 0; i < n; i++) y = (byte)(QrTables.GfMul(y, x) ^ msg[i]);
            if (y != 0) return false;
        }

        Array.Copy(msg, 0, data, 0, data.Length);
        return true;
    }
}
