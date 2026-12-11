using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using iTextSharp.text.exceptions;
using iTextSharp.text.pdf;
using PDFQFZ.Library;

namespace PDFQFZ.WPF.Services
{
    /// <summary>盖章参数（从原 Form1 的实例字段参数化而来）。</summary>
    internal sealed class StampOptions
    {
        public string StampImagePath;        // 印章原图路径
        public string OutputPath;            // 输出目录
        public int QfzType;                  // 骑缝章类型 0加盖/1不加/2单页/3双页/4随意
        public bool RemoveWhite;             // 去除白色背景
        // V1.3.0：去白容差。此前骑缝章基准图在 PrepareStampResources 里硬编码 20，
        // 而页面章走 placement.WhiteTransparencyTolerance（来自印章参数 sp.Tolerance）——
        // 用户把容差调大只对页面章生效，同一张 PDF 上两类章抠白程度不一致。
        public int WhiteTolerance = 20;     // 去白容差（0-50 有效，见 WhiteTransparencyHelper.ClampTolerance）
        public int Opacity;                  // 印章不透明度
        public int Rotation;                 // 印章旋转角度
        public bool OriginalRotationCrop;    // 旋转切边（qbflag==0）
        public int SizeMm;                   // 印章尺寸(mm)
        public int WzType;                   // 骑缝章位置 0下/1上/2左/3右
        public int WzPercent;                // 骑缝章位置百分比
        public int MaxSplit;                 // 骑缝章最大分割数
// V1.1.0.3：骑缝章首/尾页章宽可配置（占章总宽 %，0-100；关闭=回退旧保底逻辑）  V1.1.0.4：默认20、范围5~45
        public bool SeamFirstEnabled = true; // 首页章宽开关
        public int SeamFirstRatio = 20;      // 首页章宽占比 %
        public bool SeamLastEnabled = true;  // 尾页章宽开关
        public int SeamLastRatio = 20;       // 尾页章宽占比 %
        // V1.1.1.4：原文浮于章上——true 时章画到文字层之下（GetUnderContent），合同原文压在章图案之上；
        // false=默认章压字（GetOverContent，所见即所得）
        public bool StampUnderText;
        public StampPlacementCollection Placements;   // 页面章放置集合
        // V2.4.0.96：文字水印框列表（预览放置的水印框快照；null/空 = 不加文字水印，与盖章互不干扰）
        public List<WatermarkBox> Watermarks;
        // V2.4.0.58：盖章渲染（纹理/色偏）参数——骑缝章基准图同步应用，保证与页面章渲染一致
        public bool TextureEnabled;
        public int TextureSeed;
        public int TextureBrightness, TextureBlob, TextureGradient, TextureWhite, TextureSpot, TextureRadial, TextureCast;
        public float TextureKb, TextureKblob, TextureKgrad, TextureKwhite, TextureKspot, TextureKradial, TextureKcast;
    }

    /// <summary>
    /// 盖章引擎：从原 Form1.cs 移植的核心业务（iTextSharp 盖章、图片处理、骑缝章、转图）。
    /// 纯逻辑，不依赖任何 UI 控件；进度与提示通过回调上抛。
    /// 数字签名 / PDF密码加密功能已于 V2.3.2 移除。
    /// </summary>
    internal static class StampEngine
    {
        /// <summary>V1.0.0.38：文字水印高频诊断日志开关（默认关；config.ini diagWatermark=1 时由壳层启动注入）。关时跳过逐行/逐框写盘 I/O。</summary>
        public static bool DiagEnabled = false;

        // V1.1.1.16：每次盖章在输出文件旁边写一份《自检报告.txt》——把"这页有什么、章画在哪层"写清楚，
        // 用户只要把这份 txt 发回来就能定位"章被什么盖住"，不必上传整份合同。
        [ThreadStatic] private static System.Text.StringBuilder _diagReport;

        private static void DiagReportLine(string line)
        {
            System.Text.StringBuilder sb = _diagReport;
            if (sb == null) return;
            try { sb.AppendLine(line); } catch { }
        }

        private static void WriteDiagReport(string outputPath)
        {
            try
            {
                System.Text.StringBuilder sb = _diagReport;
                if (sb == null || sb.Length == 0) return;
                System.IO.File.WriteAllText(outputPath + ".自检报告.txt", sb.ToString(), System.Text.Encoding.UTF8);
            }
            catch { }
            finally { _diagReport = null; }
        }
        // ===== 打点结束 =====

        // ===================== 印章资源准备 =====================
        /// <summary>准备骑缝章图像。返回 false 表示失败（日志已写）。</summary>
        public static bool PrepareStampResources(
            StampOptions opt,
            out Bitmap seamImage,
            out float xzbl,
            Action<string> log)
        {
            seamImage = null;
            xzbl = 1f;

            // V2.4.0.55：空值容错——OutputPath 仅用于骑缝章资源预备的目录存在性检查/创建，
            // 为空时跳过（修复 Directory.CreateDirectory("") 抛"路径不能为空字符串或全为空白"）
            if (!string.IsNullOrWhiteSpace(opt.OutputPath) && !Directory.Exists(opt.OutputPath))
            {
                Directory.CreateDirectory(opt.OutputPath);
            }

            try
            {
                // 无盖章、无印章：占位图走"仅输出文件"流程
                if (opt.QfzType == 1 && (opt.Placements == null || opt.Placements.Count == 0)
                    && (string.IsNullOrEmpty(opt.StampImagePath) || !File.Exists(opt.StampImagePath)))
                {
                    seamImage = new Bitmap(1, 1);
                    return true;
                }

                seamImage = new Bitmap(opt.StampImagePath);
                if (opt.RemoveWhite)
                {
                    // 去白返回新位图，旧图必须释放——否则每次资源准备至少泄漏一张全尺寸 GDI+ 位图
                    // （批量盖章成百上千次时，GDI 句柄逼近上限，表现为随机的「参数无效/OutOfMemory」）
                    Bitmap whitened = WhiteTransparencyHelper.Apply(seamImage, opt.WhiteTolerance);
                    seamImage.Dispose();
                    seamImage = whitened;
                }
                if (opt.Opacity < 100)
                {
                    seamImage = SetImageOpacity(seamImage, opt.Opacity); // 原地改 alpha，返回同一实例（不可在此释放）
                }
                // V2.4.0.58：盖章渲染（纹理/色偏）同步应用到骑缝章基准图（对齐页面章 CreatePlacementBitmap 的
                // 去白→透明度→纹理→旋转 顺序；种子每次资源准备固定一次，骑缝章各页切片纹理一致）
                if (opt.TextureEnabled
                    && (opt.TextureBrightness > 0 || opt.TextureBlob > 0
                        || opt.TextureGradient > 0 || opt.TextureWhite > 0
                        || opt.TextureSpot > 0 || opt.TextureRadial > 0
                        || opt.TextureCast > 0))
                {
                    seamImage = ApplyInkTexture(seamImage, opt.TextureSeed,
                        opt.TextureBrightness, opt.TextureBlob,
                        opt.TextureGradient, opt.TextureWhite,
                        opt.TextureSpot, opt.TextureRadial,
                        opt.TextureCast,
                        opt.TextureKb, opt.TextureKblob, opt.TextureKgrad,
                        opt.TextureKwhite, opt.TextureKspot,
                        opt.TextureKradial, opt.TextureKcast);
                }
                if (opt.Rotation != 0)
                {
                    int iw = seamImage.Width;
                    Bitmap rotated = RotateImg(seamImage, opt.Rotation, true); // v2.4.0.76: 固定切边（骑缝章与页面章统一）
                    seamImage.Dispose();   // 旋转返回新图，旧图释放（否则批量时同样泄漏）
                    seamImage = rotated;
                    xzbl = 1f * seamImage.Width / iw;
                }
                return true;
            }
            catch (Exception ex)
            {
                log("印章准备失败：" + ex.Message);
                if (seamImage != null) { seamImage.Dispose(); seamImage = null; }
                return false;
            }
        }

        /// <summary>
        /// V1.1.1.8：给内容流叠加 PDF 正片叠底（Multiply）混合模式。
        /// <para>
        /// 用途：「原文浮于章上」开启时，若该页被整页图片覆盖（扫描件/OCR件/整页底图），
        /// 章画到文字层之下会被图片完全盖住。此前直接回退为「章压原文」，
        /// 结果红章把黑字整个遮住——正是用户反馈的「公章盖住文字，效果不好」。
        /// </para>
        /// <para>
        /// 改为在覆盖层（over content）以 Multiply 叠加画章：PDF 混合模式与真实印油一致——
        /// 章身红油与页面正片叠底，<b>黑字处仍清晰可辨</b>、白纸处呈红色，
        /// 章的透明处（alpha=0）不改变页面。相比「栅格化+合成+恢复深色像素」，
        /// 此法保留矢量文字可选中，且不依赖 PDF 内部结构、不增加体积。
        /// </para>
        /// <para>
        /// 注意：混合模式是内容流状态，需在 AddImage 之前设置；对同一内容流后续绘制生效。
        /// </para>
        /// </summary>
        private static void ApplyMultiplyBlend(PdfContentByte cb)
        {
            try
            {
                if (cb == null) return;
                cb.SaveState();
                PdfGState gs = new PdfGState();
                gs.BlendMode = new PdfName("Multiply"); // iTextSharp 5.x 的 PdfGState.BlendMode 为 PdfName
                cb.SetGState(gs);
            }
            catch
            {
                // 混合模式设置失败不应中断盖章：最坏退回默认（章压原文），与改动前行为一致
            }
        }

        /// <summary>
        /// V1.1.1.8：撤销 <see cref="ApplyMultiplyBlend"/> 的混合模式。
        /// PdfStamper 在同一页内复用同一个 PdfContentByte 对象，且该对象跨页延续，
        /// 不还原会让 Multiply 泄漏到同页后续绘制（叠字/文字水印）与后续页面的印章上。
        /// 必须与 ApplyMultiplyBlend 的 SaveState 成对调用。
        /// </summary>
        private static void RestoreContentState(PdfContentByte cb)
        {
            try { if (cb != null) cb.RestoreState(); }
            catch { /* 还原失败不影响已写内容 */ }
        }

        // ===================== 盖章核心 =====================
        /// <summary>V1.1.1.5：判断某页是否被整页图片覆盖（扫描件/OCR件/整页底图）。
        /// 衬底模式（GetUnderContent）下章会被这类图片完全盖住→看不见，需自动回落章压字。
        /// 判定：顶层 XObject 有图片且像素宽高均≥页面点数（72dpi 下 1px=1pt，扫描件 dpi 更高像素只会更大）。
        /// Resources 可能继承自父节点，沿 PARENT 链向上找。</summary>
        private static bool PageCoveredByFullImage(PdfReader reader, int page)
        {
            try
            {
                if (reader == null || page < 1 || page > reader.NumberOfPages) return false;
                var size = reader.GetPageSizeWithRotation(page);
                float pw = size.Width, ph = size.Height;
                if (pw <= 0 || ph <= 0) return false;
                if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " 页面pt=" + pw.ToString("F0") + "x" + ph.ToString("F0") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                PdfDictionary dict = reader.GetPageN(page);
                PdfDictionary res = null;
                int guard = 0;
                while (dict != null && guard++ < 10)
                {
                    res = dict.GetAsDict(PdfName.RESOURCES);
                    if (res != null) break;
                    dict = dict.GetAsDict(PdfName.PARENT);
                }
                if (res == null) { if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " 无Resources(含PARENT链) → 判false" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { } return false; }
                PdfDictionary xobjs = res.GetAsDict(PdfName.XOBJECT);
                if (xobjs == null) { if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " 有Resources但无XObject → 判false（文字版PDF正常路径）" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { } return false; }
                int imgTotal = 0, skipTransparent = 0, skipSmallDraw = 0;
                foreach (PdfName key in xobjs.Keys)
                {
                    PdfStream st = PdfReader.GetPdfObject(xobjs.Get(key)) as PdfStream;
                    if (st == null) continue;
                    if (!PdfName.IMAGE.Equals(st.GetAsName(PdfName.SUBTYPE))) continue;
                    imgTotal++;
                    PdfNumber w = st.GetAsNumber(PdfName.WIDTH);
                    PdfNumber h = st.GetAsNumber(PdfName.HEIGHT);
                    if (w == null || h == null) { if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " XObject#" + imgTotal + " 无WIDTH/HEIGHT → 跳过" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { } continue; }

                    // V1.1.1.6 误判修复①：带透明通道（SMask/软掩码）的图片不算"整页覆盖"。
                    // 半透明 logo、带 alpha 的 Word 导出底图不会完全遮住衬于其下的印章，不应触发回落。
                    if (st.GetAsDict(PdfName.SMASK) != null)
                    {
                        skipTransparent++;
                        if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " XObject#" + imgTotal + " 像素=" + w.IntValue + "x" + h.IntValue + " 有SMask(透明通道) → 不算整页覆盖，跳过" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                        continue;
                    }

                    // V1.1.1.6 误判修复②：像素尺寸大 ≠ 铺满页面。必须叠加"实际绘制尺寸"判定——
                    // 扫描件是 1:1 铺满（缩放矩阵≈1，字面尺寸≈页面点尺寸）；
                    // Word/合同导出的大图往往被缩小后放在页角，按像素尺寸判定会把它们误当扫描件，
                    // 从而静默推翻用户的"原文浮于章上"设置（v1.1.1.5 的实际投诉根因）。
                    float drawW = 0f, drawH = 0f;
                    if (!TryGetImageDrawSize(reader, page, key, out drawW, out drawH))
                    {
                        // 拿不到绘制矩阵（内容流被压缩/异常）→ 保守判 false，让用户设置按原意生效
                        skipSmallDraw++;
                        if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " XObject#" + imgTotal + " 无法解析绘制矩阵 → 保守判false（保用户设置）" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                        continue;
                    }
                    // 覆盖判定：绘制尺寸 ≥ 页面尺寸 98%（留 2% 容差，避免扫描件因边框/裁切差异漏判）
                    bool cover = drawW >= pw * 0.98f && drawH >= ph * 0.98f;
                    if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " XObject#" + imgTotal + " 像素=" + w.IntValue + "x" + h.IntValue + " 绘制=" + drawW.ToString("F1") + "x" + drawH.ToString("F1") + "pt 页面pt=" + pw.ToString("F0") + "x" + ph.ToString("F0") + " → " + (cover ? "整页覆盖(扫描件)" : "未铺满") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                    if (cover) return true;
                }
                if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " 共" + imgTotal + "个图片XObject(透明跳过" + skipTransparent + "/矩阵未知跳过" + skipSmallDraw + ")，无一铺满整页 → 判false，按StampUnderText原意执行" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
            }
            catch (Exception exC)
            {
                if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [COVER] page=" + page + " 异常→判false：" + exC.Message + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
            }
            return false;
        }

        /// <summary>V1.1.1.6：解析某图片 XObject 在该页的实际绘制尺寸（pt）。
        /// 自包含实现：直接扫 PdfReader.GetPageContent 返回的已解码内容流字节，
        /// 手工做 token 切分，只跟踪 q/Q 栈、cm（CTM 累乘）和 Do（取图片固有尺寸×当前 CTM）。
        /// 刻意不依赖 iTextSharp 内部 parser/tokenizer 类型（那些在不同小版本间可见性不稳定），
        /// 保证编译可预期；解析失败一律返回 false，由调用方"保守不回落"。
        /// 注意：GetPageContent 已解码 Flate，故可直接按 PDF 语法扫；数组对象 (...)/dict<<>> 用深度计数跳过。</summary>
        private static bool TryGetImageDrawSize(PdfReader reader, int page, PdfName xobjName, out float drawW, out float drawH)
        {
            drawW = 0f; drawH = 0f;
            try
            {
                PdfDictionary pageDict = reader.GetPageN(page);
                if (pageDict == null) return false;
                byte[] content = PdfReader.GetPageContent(pageDict);
                if (content == null || content.Length == 0) return false;

                // 目标名称：PdfName.ToString() 形如 "/Im0"，取去掉前导斜杠的部分
                string target = xobjName.ToString();
                if (string.IsNullOrEmpty(target)) return false;
                if (target[0] == '/') target = target.Substring(1);

                // 先取图片固有像素尺寸（ctm 为单位阵时的结果就是像素尺寸，这里用绝对值兜底）
                PdfDictionary res = pageDict.GetAsDict(PdfName.RESOURCES);
                PdfDictionary xobjs = res == null ? null : res.GetAsDict(PdfName.XOBJECT);
                PdfStream stm = xobjs == null ? null : PdfReader.GetPdfObject(xobjs.Get(xobjName)) as PdfStream;
                if (stm == null) return false;
                var wN = stm.GetAsNumber(PdfName.WIDTH);
                var hN = stm.GetAsNumber(PdfName.HEIGHT);
                if (wN == null || hN == null) return false;
                int pxW = Math.Abs(wN.IntValue), pxH = Math.Abs(hN.IntValue);
                if (pxW <= 0 || pxH <= 0) return false;

                // CTM 状态：6 元素仿射 [a b c d e f]
                float[] ctm = new float[] { 1f, 0f, 0f, 1f, 0f, 0f };
                var qs = new System.Collections.Generic.Stack<float[]>();
                var operands = new System.Collections.Generic.List<float>(6);
                bool pendingTarget = false; // 扫描期局部标记：最近读到的名称是否命中目标（不设静态字段，避免批处理并发串扰）

                int i = 0, n = content.Length;
                while (i < n)
                {
                    byte b = content[i];
                    // 空白与注释
                    if (b == 0x20 || b == 0x0A || b == 0x0D || b == 0x09 || b == 0x0C || b == 0x00) { i++; continue; }
                    if (b == (byte)'%')
                    {
                        i++;
                        while (i < n && content[i] != 0x0A && content[i] != 0x0D) i++;
                        continue;
                    }
                    // 数组 (...)：深度计数跳过（内嵌图像 BPC/Color 指令在数组里，不影响 CTM）
                    if (b == (byte)'(')
                    {
                        i++; int depth = 1;
                        while (i < n && depth > 0)
                        {
                            if (content[i] == (byte)'\\') { i += 2; continue; }
                            if (content[i] == (byte)'(') depth++;
                            else if (content[i] == (byte)')') depth--;
                            i++;
                        }
                        continue;
                    }
                    // 字典 <<...>>：深度计数跳过
                    if (b == (byte)'<' && i + 1 < n && content[i + 1] == (byte)'<')
                    {
                        i += 2; int depth = 2;
                        while (i < n && depth > 0)
                        {
                            if (content[i] == (byte)'<' && i + 1 < n && content[i + 1] == (byte)'<') { depth++; i += 2; continue; }
                            if (content[i] == (byte)'>' && i + 1 < n && content[i + 1] == (byte)'>') { depth--; i += 2; continue; }
                            i++;
                        }
                        continue;
                    }
                    // 十六进制串 <...>：跳过（SMask 引用等）
                    if (b == (byte)'<')
                    {
                        i++; while (i < n && content[i] != (byte)'>') i++; i++; continue;
                    }
                    // 数字（可能带小数点/负号）
                    if ((b >= (byte)'0' && b <= (byte)'9') || b == (byte)'.' || b == (byte)'-' || b == (byte)'+')
                    {
                        int st = i;
                        if (content[i] == (byte)'-' || content[i] == (byte)'+') i++;
                        while (i < n)
                        {
                            byte d = content[i];
                            if ((d >= (byte)'0' && d <= (byte)'9') || d == (byte)'.' || d == (byte)'-' || d == (byte)'+') { i++; continue; }
                            break;
                        }
                        string numStr = System.Text.Encoding.ASCII.GetString(content, st, i - st);
                        float fv;
                        if (float.TryParse(numStr, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out fv))
                        {
                            operands.Add(fv);
                        }
                        continue;
                    }
                    // 名称 /Name
                    if (b == (byte)'/')
                    {
                        i++; int st = i;
                        while (i < n)
                        {
                            byte d = content[i];
                            bool delim = d <= 0x20 || d == (byte)'/' || d == (byte)'(' || d == (byte)')' ||
                                         d == (byte)'<' || d == (byte)'>' || d == (byte)'[' || d == (byte)']' ||
                                         d == (byte)'{' || d == (byte)'}' || d == (byte)'/' || d == (byte)'%';
                            if (delim) break;
                            i++;
                        }
                        operands.Add(float.NaN); // 占位：名称与数字混栈，用 NaN 标记
                        // 直接判断是否是我们要的 Do 目标（简化：记录最近名称）
                        if (System.Text.Encoding.ASCII.GetString(content, st, i - st) == target) pendingTarget = true;
                        continue;
                    }
                    // 操作符（其余可见字符）
                    {
                        int st = i;
                        while (i < n)
                        {
                            byte d = content[i];
                            bool delim = d <= 0x20 || d == (byte)'/' || d == (byte)'(' || d == (byte)')' ||
                                         d == (byte)'[' || d == (byte)']' || d == (byte)'{' || d == (byte)'}' ||
                                         d == (byte)'<' || d == (byte)'>' || d == (byte)'%';
                            if (delim) break;
                            i++;
                        }
                        string op = System.Text.Encoding.ASCII.GetString(content, st, i - st);
                        if (op.Length == 0) { i++; continue; }

                        if (op == "q") { qs.Push((float[])ctm.Clone()); }
                        else if (op == "Q") { if (qs.Count > 0) ctm = qs.Pop(); }
                        else if (op == "cm" && operands.Count >= 6)
                        {
                            float[] m = new float[6];
                            for (int k = 5; k >= 0; k--) m[k] = operands[operands.Count - 6 + k];
                            ctm = MulMatrix(m, ctm);
                        }
                        else if (op == "Do" && pendingTarget)
                        {
                            // 命中目标图片：绘制尺寸 = 固有像素 × 当前 CTM 缩放
                            float sx = (float)Math.Sqrt(Math.Abs(ctm[0] * ctm[3] - ctm[1] * ctm[2]));
                            if (sx <= 0.0001f) sx = Math.Abs(ctm[0]) > 0.0001f ? Math.Abs(ctm[0]) : Math.Abs(ctm[3]);
                            drawW = pxW * sx;
                            drawH = pxH * sx;
                            return true;
                        }
                        pendingTarget = false;
                        operands.Clear();
                    }
                }
            }
            catch { return false; }
            return false;
        }


        /// <summary>V1.1.1.14：取该页的 /Resources（/Resources 可能继承自父节点，沿 PARENT 链向上找）。</summary>
        private static PdfDictionary FindPageResources(PdfDictionary pageDict)
        {
            PdfDictionary dict = pageDict;
            int guard = 0;
            while (dict != null && guard++ < 10)
            {
                PdfDictionary res = dict.GetAsDict(PdfName.RESOURCES);
                if (res != null) return res;
                dict = dict.GetAsDict(PdfName.PARENT);
            }
            return null;
        }

        /// <summary>V1.1.1.14：收集该页所有图片的实际绘制包围盒（用户空间 pt），并递归进入 Form XObject。
        /// 语义依据 PDF 32000-1 §8.9.5：图片 XObject 画在**单位正方形**里，CTM 的 a/d 就是它的绘制尺寸（pt），
        /// 不是"像素尺寸 × 缩放"。旧的 TryGetImageDrawSize 按像素乘缩放，会把任意小图算成铺满整页。
        /// 同时必须递归 Form XObject：整页内容包在一个 Form 里时，页面自身 Resources 查不到 /Image，
        /// 旧判据直接判"未铺满"→ 章走 GetUnderContent → 被页面图盖住（V1.1.1.14 修的正是这一类）。
        /// transparentBoxes 收带 /SMask 的图：覆盖判定要跳过它们（保持 V1.1.1.6 行为），
        /// 遮挡判定要用它们（带 SMask 的图也可能是不透明的，宁可多判不漏判）。</summary>
        private static void CollectPageImageBoxes(PdfReader reader, int page,
            List<iTextSharp.text.Rectangle> opaqueBoxes, List<iTextSharp.text.Rectangle> transparentBoxes,
            bool[] sawOpaquePaint)
        {
            try
            {
                if (reader == null || page < 1 || page > reader.NumberOfPages) return;
                PdfDictionary pageDict = reader.GetPageN(page);
                if (pageDict == null) return;
                byte[] content = PdfReader.GetPageContent(pageDict);
                if (content == null || content.Length == 0) return;
                iTextSharp.text.Rectangle psz = reader.GetPageSize(page);
                float pw = psz.Width, ph = psz.Height;
                int rot = reader.GetPageRotation(page);
                if (rot == 90 || rot == 270) { pw = psz.Height; ph = psz.Width; }
                CollectImageBoxesFromContent(content, FindPageResources(pageDict),
                    new float[] { 1f, 0f, 0f, 1f, 0f, 0f }, pw, ph, opaqueBoxes, transparentBoxes, sawOpaquePaint, 0);
                DiagReportLine("    扫描结果：不透明框=" + opaqueBoxes.Count + " 透明框=" + transparentBoxes.Count
                    + " 存在不透明绘制=" + (sawOpaquePaint != null && sawOpaquePaint.Length > 0 && sawOpaquePaint[0]));
                try
                {
                    var sorted = new List<iTextSharp.text.Rectangle>(opaqueBoxes);
                    sorted.Sort((a, b) => (b.Width * b.Height).CompareTo(a.Width * a.Height));
                    int lim = sorted.Count < 6 ? sorted.Count : 6;
                    for (int q = 0; q < lim; q++)
                    {
                        var rb = sorted[q];
                        DiagReportLine("      框#" + (q + 1) + " (" + rb.Left.ToString("0.0") + "," + rb.Bottom.ToString("0.0")
                            + ")-(" + rb.Right.ToString("0.0") + "," + rb.Top.ToString("0.0") + ") 尺寸="
                            + rb.Width.ToString("0.0") + "x" + rb.Height.ToString("0.0") + " 占页="
                            + (100f * rb.Width * rb.Height / (pw * ph)).ToString("0.0") + "%");
                    }
                }
                catch { }
            }
            catch { }
        }

        /// <summary>V1.1.1.14：扫内容流，跟踪 q/Q 栈与 cm，遇到 Do 时按 XObject 类型分别处理
        /// （/Image → 记包围盒；/Form → 矩阵复合后递归）。内联图片 BI...ID...EI 整体跳过。
        /// 另外记"填充矩形"：白底块/贴图底衬同样会把下层章盖掉，只是它们不是图片，光看 XObject 抓不到。
        /// sawOpaquePaint 输出"这一页存在任何可能不透明覆盖物"，供 PageIsTextOnly 做准入判断。</summary>
        private static void CollectImageBoxesFromContent(byte[] content, PdfDictionary res, float[] baseCtm,
            float pageW, float pageH,
            List<iTextSharp.text.Rectangle> opaqueBoxes, List<iTextSharp.text.Rectangle> transparentBoxes,
            bool[] sawOpaquePaint, int depth)
        {
            if (content == null || content.Length == 0 || depth > 8) return;

            float[] ctm = (float[])baseCtm.Clone();
            var qs = new System.Collections.Generic.Stack<float[]>();
            var operands = new System.Collections.Generic.List<float>(8);
            var pendingRects = new List<iTextSharp.text.Rectangle>();
            string lastName = null; // 最近读到的名称（/Im0 Do 的 "Im0"）
            // V1.1.1.15：填充矩形"够大"的门槛降到页面 2.5%（≈A4 上 40×40mm）——
            // 再小的一块也可能正好盖住半枚章，故所有填充矩形都进 opaqueBoxes 供"章框相交"精判，
            // 只有达到这个面积的才把整页判成"非纯文字页"。
            float bigRectArea = pageW * pageH * 0.025f;

            int i = 0, n = content.Length;
            while (i < n)
            {
                byte b = content[i];
                if (b == 0x20 || b == 0x0A || b == 0x0D || b == 0x09 || b == 0x0C || b == 0x00) { i++; continue; }
                if (b == (byte)'%')
                {
                    i++;
                    while (i < n && content[i] != 0x0A && content[i] != 0x0D) i++;
                    continue;
                }
                // 字面串 (...)
                if (b == (byte)'(')
                {
                    i++; int d = 1;
                    while (i < n && d > 0)
                    {
                        if (content[i] == (byte)'\\') { i += 2; continue; }
                        if (content[i] == (byte)'(') d++;
                        else if (content[i] == (byte)')') d--;
                        i++;
                    }
                    operands.Add(float.NaN);
                    continue;
                }
                // 字典 <<...>>
                if (b == (byte)'<' && i + 1 < n && content[i + 1] == (byte)'<')
                {
                    i += 2; int d = 2;
                    while (i < n && d > 0)
                    {
                        if (content[i] == (byte)'<' && i + 1 < n && content[i + 1] == (byte)'<') { d++; i += 2; continue; }
                        if (content[i] == (byte)'>' && i + 1 < n && content[i + 1] == (byte)'>') { d--; i += 2; continue; }
                        i++;
                    }
                    operands.Add(float.NaN);
                    continue;
                }
                // 十六进制串 <...>
                if (b == (byte)'<')
                {
                    i++; while (i < n && content[i] != (byte)'>') i++; i++;
                    operands.Add(float.NaN);
                    continue;
                }
                if (b == (byte)'[' || b == (byte)']' || b == (byte)'{' || b == (byte)'}' ||
                    b == (byte)')' || b == (byte)'>')
                {
                    i++;
                    continue;
                }
                // 数字
                if ((b >= (byte)'0' && b <= (byte)'9') || b == (byte)'.' || b == (byte)'-' || b == (byte)'+')
                {
                    int st = i;
                    if (content[i] == (byte)'-' || content[i] == (byte)'+') i++;
                    while (i < n)
                    {
                        byte d = content[i];
                        if ((d >= (byte)'0' && d <= (byte)'9') || d == (byte)'.' || d == (byte)'-' || d == (byte)'+') { i++; continue; }
                        break;
                    }
                    float fv;
                    if (float.TryParse(System.Text.Encoding.ASCII.GetString(content, st, i - st),
                            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out fv))
                    {
                        operands.Add(fv);
                    }
                    continue;
                }
                // 名称 /Name
                if (b == (byte)'/')
                {
                    i++; int st = i;
                    while (i < n)
                    {
                        byte d = content[i];
                        bool delim = d <= 0x20 || d == (byte)'/' || d == (byte)'(' || d == (byte)')' ||
                                     d == (byte)'<' || d == (byte)'>' || d == (byte)'[' || d == (byte)']' ||
                                     d == (byte)'{' || d == (byte)'}' || d == (byte)'%';
                        if (delim) break;
                        i++;
                    }
                    if (i > st) lastName = System.Text.Encoding.ASCII.GetString(content, st, i - st);
                    operands.Add(float.NaN);
                    continue;
                }
                // 操作符
                {
                    int st = i;
                    while (i < n)
                    {
                        byte d = content[i];
                        bool delim = d <= 0x20 || d == (byte)'/' || d == (byte)'(' || d == (byte)')' ||
                                     d == (byte)'[' || d == (byte)']' || d == (byte)'{' || d == (byte)'}' ||
                                     d == (byte)'<' || d == (byte)'>' || d == (byte)'%';
                        if (delim) break;
                        i++;
                    }
                    string op = System.Text.Encoding.ASCII.GetString(content, st, i - st);
                    if (op.Length == 0) { i++; continue; }

                    if (op == "q") { qs.Push((float[])ctm.Clone()); }
                    else if (op == "Q") { if (qs.Count > 0) ctm = qs.Pop(); }
                    else if (op == "cm" && operands.Count >= 6)
                    {
                        float[] m = new float[6];
                        for (int k = 5; k >= 0; k--) m[k] = operands[operands.Count - 6 + k];
                        ctm = MulMatrix(m, ctm);
                    }
                    else if (op == "Do" && !string.IsNullOrEmpty(lastName) && res != null)
                    {
                        PdfDictionary xobjs = res.GetAsDict(PdfName.XOBJECT);
                        PdfStream stm = xobjs == null ? null : PdfReader.GetPdfObject(xobjs.Get(new PdfName(lastName))) as PdfStream;
                        if (stm != null)
                        {
                            PdfName sub = stm.GetAsName(PdfName.SUBTYPE);
                            if (PdfName.IMAGE.Equals(sub))
                            {
                                bool hasMask = stm.GetAsDict(PdfName.SMASK) != null || stm.GetAsStream(PdfName.SMASK) != null;
                                AddUnitSquareBox(ctm, hasMask ? transparentBoxes : opaqueBoxes);
                                MarkOpaquePaint(sawOpaquePaint);
                            }
                            else if (PdfName.FORM.Equals(sub))
                            {
                                float[] fm = ReadMatrixArray(stm.GetAsArray(PdfName.MATRIX));
                                float[] childCtm = MulMatrix(fm, ctm);
                                PdfDictionary childRes = stm.GetAsDict(PdfName.RESOURCES) ?? res;
                                byte[] childContent = null;
                                // iTextSharp 5 的 GetStreamBytes 只接受 PRStream（PdfStream 是基类），
                                // 未完全解析的流会拿不到 PRStream，此时跳过该 Form（保守：不改变原有层决策）。
                                PRStream prs = stm as PRStream;
                                if (prs != null) { try { childContent = PdfReader.GetStreamBytes(prs); } catch { } }
                                if (childContent != null && childContent.Length > 0)
                                {
                                    CollectImageBoxesFromContent(childContent, childRes, childCtm,
                                        pageW, pageH, opaqueBoxes, transparentBoxes, sawOpaquePaint, depth + 1);
                                }
                            }
                        }
                    }
                    else if (op == "re" && operands.Count >= 4)
                    {
                        // 记下路径里的矩形；是否"画出来"由后面的填充操作符决定
                        float rx = operands[operands.Count - 4], ry = operands[operands.Count - 3];
                        float rw = operands[operands.Count - 2], rh = operands[operands.Count - 1];
                        if (rw < 0f) { rx += rw; rw = -rw; }
                        if (rh < 0f) { ry += rh; rh = -rh; }
                        if (rw > 0.5f && rh > 0.5f) pendingRects.Add(TransformBox(ctm, rx, ry, rw, rh));
                    }
                    else if (op == "f" || op == "F" || op == "f*" || op == "B" || op == "B*" || op == "b" || op == "b*")
                    {
                        // 填充路径：只有"大面积"矩形才当作可能遮挡章的不透明底块（小表格单元/下划线不参与，
                        // 避免把正常表格页全判成遮挡，白白牺牲"原文浮于章上"的衬底效果）
                        if (bigRectArea > 0f)
                        {
                            for (int k = 0; k < pendingRects.Count; k++)
                            {
                                var rb = pendingRects[k];
                                opaqueBoxes.Add(rb); // 全部入列：由 StampBoxHitByImage 按"是否真压在章框上"精判
                                if (rb.Width * rb.Height >= bigRectArea) MarkOpaquePaint(sawOpaquePaint);
                            }
                        }
                        pendingRects.Clear();
                    }
                    else if (op == "sh")
                    {
                        // 渐变填充：整页铺一层色也照样挡章
                        MarkOpaquePaint(sawOpaquePaint);
                    }
                    else if (op == "n" || op == "W" || op == "W*" || op == "S" || op == "s")
                    {
                        pendingRects.Clear(); // 不填充的路径（裁剪/描边）不遮挡
                    }
                    else if (op == "BI")
                    {
                        // 内联图片：BI <参数> ID <二进制> EI —— 直接跳到 EI，避免二进制被当操作符误解析
                        int idPos = IndexOfPdfToken(content, i, "ID");
                        if (idPos < 0) break;
                        int eiPos = IndexOfPdfToken(content, idPos + 2, "EI");
                        if (eiPos < 0) break;
                        // V1.1.1.15：内联图片同样画在单位正方形里，且同样会盖住下层章
                        AddUnitSquareBox(ctm, opaqueBoxes);
                        MarkOpaquePaint(sawOpaquePaint);
                        i = eiPos + 2;
                    }

                    lastName = null;
                    operands.Clear();
                }
            }
        }

        /// <summary>V1.1.1.14：把矩形 (x,y,w,h) 四角经 CTM 变换后的 min/max 记成一个包围盒。</summary>
        private static iTextSharp.text.Rectangle TransformBox(float[] ctm, float x, float y, float w, float h)
        {
            float x0 = ctm[0] * x + ctm[2] * y + ctm[4];
            float y0 = ctm[1] * x + ctm[3] * y + ctm[5];
            float x1 = ctm[0] * (x + w) + ctm[2] * y + ctm[4];
            float y1 = ctm[1] * (x + w) + ctm[3] * y + ctm[5];
            float x2 = ctm[0] * x + ctm[2] * (y + h) + ctm[4];
            float y2 = ctm[1] * x + ctm[3] * (y + h) + ctm[5];
            float x3 = ctm[0] * (x + w) + ctm[2] * (y + h) + ctm[4];
            float y3 = ctm[1] * (x + w) + ctm[3] * (y + h) + ctm[5];
            float minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
            float maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
            float minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
            float maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
            return new iTextSharp.text.Rectangle(minX, minY, maxX, maxY);
        }

        /// <summary>V1.1.1.14：把单位正方形经 CTM 变换后的 min/max 记成一个包围盒（退化尺寸忽略）。</summary>
        private static void AddUnitSquareBox(float[] ctm, List<iTextSharp.text.Rectangle> boxes)
        {
            if (boxes == null) return;
            float x0 = ctm[4], y0 = ctm[5];
            float x1 = ctm[0] + ctm[4], y1 = ctm[1] + ctm[5];
            float x2 = ctm[2] + ctm[4], y2 = ctm[3] + ctm[5];
            float x3 = ctm[0] + ctm[2] + ctm[4], y3 = ctm[1] + ctm[3] + ctm[5];
            float minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
            float maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
            float minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
            float maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
            if (maxX - minX < 0.5f || maxY - minY < 0.5f) return;
            boxes.Add(new iTextSharp.text.Rectangle(minX, minY, maxX, maxY));
        }

        /// <summary>V1.1.1.14：读 /Matrix（缺省单位阵）。</summary>
        private static float[] ReadMatrixArray(PdfArray arr)
        {
            float[] m = new float[] { 1f, 0f, 0f, 1f, 0f, 0f };
            if (arr == null || arr.Size < 6) return m;
            try
            {
                for (int k = 0; k < 6; k++) m[k] = arr.GetAsNumber(k).FloatValue;
            }
            catch { return new float[] { 1f, 0f, 0f, 1f, 0f, 0f }; }
            return m;
        }

        /// <summary>V1.1.1.14：在字节流里找左右都被空白界定的 ASCII token（用于跳过内联图片的 ID/EI）。</summary>
        private static int IndexOfPdfToken(byte[] buf, int from, string token)
        {
            if (buf == null || string.IsNullOrEmpty(token)) return -1;
            byte[] t = System.Text.Encoding.ASCII.GetBytes(token);
            int n = buf.Length;
            for (int i = Math.Max(0, from); i + t.Length <= n; i++)
            {
                bool ok = true;
                for (int k = 0; k < t.Length; k++)
                {
                    if (buf[i + k] != t[k]) { ok = false; break; }
                }
                if (!ok) continue;
                bool leftOk = i == 0 || buf[i - 1] <= 0x20;
                bool rightOk = i + t.Length >= n || buf[i + t.Length] <= 0x20;
                if (leftOk && rightOk) return i;
            }
            return -1;
        }

        /// <summary>V1.1.1.14：章的包围盒是否与任一页面图片的绘制框相交。
        /// 留 2pt 容差，宁可多判不漏判：多判的后果只是改用 Multiply 上层绘制（视觉上仍等效"文字浮于章上"），
        /// 漏判的后果是章被页面图盖住 —— 正是用户反馈的"导出后上半部分没显示"。</summary>
        private static bool StampBoxHitByImage(List<iTextSharp.text.Rectangle> imageBoxes, iTextSharp.text.Rectangle stampBox)
        {
            if (imageBoxes == null || imageBoxes.Count == 0 || stampBox == null) return false;
            const float pad = 2f;
            foreach (var ib in imageBoxes)
            {
                if (ib == null) continue;
                if (stampBox.Right + pad < ib.Left || stampBox.Left - pad > ib.Right) continue;
                if (stampBox.Top + pad < ib.Bottom || stampBox.Bottom - pad > ib.Top) continue;
                return true;
            }
            return false;
        }

        /// <summary>V1.1.1.15：记录"这一页有不透明绘制物"（图片 / 内联图片 / 大面积填充 / shading）。</summary>
        private static void MarkOpaquePaint(bool[] sawOpaquePaint)
        {
            if (sawOpaquePaint != null && sawOpaquePaint.Length > 0) sawOpaquePaint[0] = true;
        }

        /// <summary>V1.1.1.15：该页是否"纯文字 / 矢量线"——没有任何可能不透明地盖住下层的东西。
        /// 只有这种页才允许把章画到页面内容下面（保留"原文浮于章上"的衬底效果）；
        /// 其余一律改画上层 + 正片叠底：正片叠底的红章压在白底、表格线、图片上都看得见，
        /// 而画在下层的章只要被任何不透明内容盖住就会缺一块（用户反馈的第 1 页缺上半）。
        /// 判不准（解析异常）时返回 false = 不当下层用，保证章一定看得见。</summary>
        private static bool PageIsTextOnly(PdfReader reader, int page)
        {
            try
            {
                if (reader == null || page < 1 || page > reader.NumberOfPages) return false;
                PdfDictionary pageDict = reader.GetPageN(page);
                if (pageDict == null) return false;
                byte[] content = PdfReader.GetPageContent(pageDict);
                if (content == null || content.Length == 0) return true; // 空页：没有东西能盖章
                iTextSharp.text.Rectangle psz = reader.GetPageSize(page);
                float pw = psz.Width, ph = psz.Height;
                int rot = reader.GetPageRotation(page);
                if (rot == 90 || rot == 270) { pw = psz.Height; ph = psz.Width; }
                var opaque = new List<iTextSharp.text.Rectangle>();
                var transparent = new List<iTextSharp.text.Rectangle>();
                bool[] saw = new bool[1];
                CollectImageBoxesFromContent(content, FindPageResources(pageDict),
                    new float[] { 1f, 0f, 0f, 1f, 0f, 0f }, pw, ph, opaque, transparent, saw, 0);
                return !saw[0];
            }
            catch { return false; }
        }

        /// <summary>3x2 仿射矩阵相乘 m × n（PDF cm 语义：先应用 n 再应用 m）。</summary>
        private static float[] MulMatrix(float[] m, float[] n)
        {
            return new float[]
            {
                m[0]*n[0] + m[1]*n[2],
                m[0]*n[1] + m[1]*n[3],
                m[2]*n[0] + m[3]*n[2],
                m[2]*n[1] + m[3]*n[3],
                m[4]*n[0] + m[5]*n[2] + n[4],
                m[4]*n[1] + m[5]*n[3] + n[5],
            };
        }
        public static bool PDFWatermark(
            StampOptions opt,
            Bitmap seamImage,
            float xzbl,
            string inputfilepath,
            string outputfilepath,
            string sourcepath,
            Action<string> log,
            Action<int, int> pageProgress = null,
            Action<bool> savingIndicator = null)
        {
            PdfReader pdfReader = null;
            PdfStamper pdfStamper = null;
            FileStream fileStream = null;
            // 骑缝章切片位图（subImages 产出 + 旋转副本）——统一在 finally 释放，避免批量时 GDI 句柄耗尽
            List<Bitmap> seamBitmaps = new List<Bitmap>();
            bool succeeded = false;
            // 本次是否真的创建/截断了输出文件——只有创建过才允许在失败时清理，
            // 否则「同路径保护」等早退分支会把用户已有的文件（可能就是源文件）删掉！
            bool outputCreated = false;
            try
            {
                // ── 前置校验（全部在开文件之前拦下）────────────────────────────
                // 缺陷修复 1：sfbl 原在 try 之外用 seamImage.Width 计算，seamImage 为 null 时抛
                //   NullReferenceException（方法内 catch 抓不到，整批只剩一句「处理过程中发生错误」）。
                // 缺陷修复 2：FileMode.Create 会先把已存在的目标文件截断为 0 字节——输出路径与源文件
                //   相同时，原 PDF 在 PdfReader 打开之前就被清零（原文件永久丢失）。
                if (seamImage == null) { log("印章准备失败：章图为空，无法继续。"); return false; }
                if (opt.SizeMm <= 0) { log("印章尺寸必须大于 0 毫米。"); return false; }
                string inFull = inputfilepath, outFull = outputfilepath;
                try { inFull = Path.GetFullPath(inputfilepath); outFull = Path.GetFullPath(outputfilepath); }
                catch { }
                if (!string.IsNullOrEmpty(inFull)
                    && string.Equals(inFull, outFull, StringComparison.OrdinalIgnoreCase))
                {
                    log("文件《" + Path.GetFileName(inputfilepath) + "》输出路径与源文件相同，已跳过以保护原文件。");
                    return false;
                }
                float sfbl = (100f * opt.SizeMm * xzbl * 72) / (25.4f * seamImage.Width);
                if (float.IsNaN(sfbl) || float.IsInfinity(sfbl) || sfbl <= 0f)
                {
                    log("印章缩放比例非法（尺寸 " + opt.SizeMm + "mm），已跳过。");
                    return false;
                }

                // 先打开源文件（成功后再创建输出流）——顺序反了会在读失败时把源文件截断
                pdfReader = new PdfReader(inputfilepath);
                fileStream = new FileStream(outputfilepath, FileMode.Create);
                outputCreated = true;
                pdfStamper = new PdfStamper(pdfReader, fileStream);

                int numberOfPages = pdfReader.NumberOfPages;
                // V1.1.1.17：自检报告改为**默认关闭**——只有 config.ini 里 diagWatermark=1（诊断模式）时才生成，
                // 平时不在用户的输出目录里留任何多余文件。需要排障时打开诊断再导出一次即可。
                if (DiagEnabled)
                {
                _diagReport = new System.Text.StringBuilder();
                try
                {
                    _diagReport.AppendLine("FileStampWatermark 自检报告  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                    _diagReport.AppendLine("版本：" + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);
                    _diagReport.AppendLine("源文件：" + inputfilepath);
                    _diagReport.AppendLine("输出文件：" + outputfilepath);
                    _diagReport.AppendLine("设置：原文浮于章上(StampUnderText)=" + opt.StampUnderText + "  章尺寸=" + opt.SizeMm + "mm  骑缝类型=" + opt.QfzType);
                    _diagReport.AppendLine("页数=" + numberOfPages);
                    for (int dp = 1; dp <= numberOfPages; dp++)
                    {
                        try
                        {
                            iTextSharp.text.Rectangle ds = pdfReader.GetPageSize(dp);
                            iTextSharp.text.Rectangle dr = pdfReader.GetPageSizeWithRotation(dp);
                            PdfDictionary pd = pdfReader.GetPageN(dp);
                            PdfArray mbA = pd == null ? null : pd.GetAsArray(PdfName.MEDIABOX);
                            PdfArray cbA = pd == null ? null : pd.GetAsArray(PdfName.CROPBOX);
                            int anCnt = 0;
                            if (pd != null) { PdfArray an = pd.GetAsArray(PdfName.ANNOTS); if (an != null) anCnt = an.Size; }
                            int clen = 0;
                            try { byte[] cc = PdfReader.GetPageContent(pd); if (cc != null) clen = cc.Length; } catch { }
                            _diagReport.AppendLine("  第" + dp + "页 显示=" + dr.Width.ToString("0.0") + "x" + dr.Height.ToString("0.0")
                                + "pt 裁切框=" + ds.Width.ToString("0.0") + "x" + ds.Height.ToString("0.0")
                                + "pt 旋转=" + pdfReader.GetPageRotation(dp)
                                + " MediaBox=" + (mbA == null ? "继承" : mbA.ToString())
                                + " CropBox=" + (cbA == null ? "无" : cbA.ToString())
                                + " 注释=" + anCnt + " 内容流字节=" + clen);
                        }
                        catch { }
                    }
                }
                catch { }
                }
                int qfzPages = 0;
                List<int> qfzList = new List<int>();

                bool skipSeamStamp = SeamStampPolicy.ShouldSkipForSinglePage(numberOfPages, opt.QfzType);
                if (!skipSeamStamp && opt.QfzType == 0)
                {
                    for (int i = 1; i <= numberOfPages; i++)
                    {
                        qfzList.Add(i);
                        qfzPages++;
                    }
                }
                else if (!skipSeamStamp && opt.QfzType == 2)
                {
                    for (int i = 1; i <= numberOfPages; i += 2)
                    {
                        qfzList.Add(i);
                        qfzPages++;
                    }
                }
                else if (!skipSeamStamp && opt.QfzType == 3)
                {
                    for (int i = 2; i <= numberOfPages; i += 2)
                    {
                        qfzList.Add(i);
                        qfzPages++;
                    }
                }
                else if (!skipSeamStamp && opt.QfzType == 4)
                {
                    foreach (int page in opt.Placements.DistinctPages(sourcepath))
                    {
                        // 越界页码过滤——与预览端口径对齐（SeamLayoutCalculator 过滤 p>=1 && p<=pageCount）。
                        // 缺陷修复：此前不过滤，残留的越界页会让 GetOverContent(page) 抛 IndexOutOfRange，
                        // 整个文件盖章失败（而预览端安静跳过该页，表现为「预览正常、生成全挂」）。
                        if (page < 1 || page > numberOfPages) continue;
                        qfzList.Add(page);
                        qfzPages++;
                    }
                }

                // V390：左/上骑缝（wzType 2/1）物理顺序反向——页1 显示章最右条（用户实测：右/下正常、左/上反）
                if (opt.WzType == 2 || opt.WzType == 1) qfzList.Reverse();

                PdfContentByte waterMarkContent;
                // V1.1.1.5：整页图片回落标记（衬底会被图片盖住的页自动改章压字，输出后统一提示一次）
                bool underFallback = false;

                if (opt.QfzType != 1 && qfzPages > 1)
                {
                    int max = opt.MaxSplit;
                    if (max < 1) max = numberOfPages; // V390：自动(0)=该PDF页数，对齐预览 GetSeamPreview（此前解析为 1 → 3 页文件 tmp=0 → subImages 除零）
                    // 段数向上取整：max 大于等于骑缝章页数时一整段盖完；
                    // 旧公式 qfzPages/max+1 在整除（如 29 页、分割数 29）时会多拆一段，导致效果减半。
                    int ss = (qfzPages + max - 1) / max;
                    // 段内页数均分：pp = qfzPages/ss，前 syy 段各多 1 页（总和恒 = qfzPages）。
                    // 缺陷修复：旧公式 ss*max/2 在 max 为奇数时整除截断，覆盖页数恒少 floor(ss/2) 页——
                    // 尾部若干页拿不到骑缝章切片（如 5 页/分割数 3 只盖 4 页、7 页/分割数 3 只盖 6 页）。
                    // max 为偶数时新旧公式完全等价（默认分割数 20 不受影响），预览端口径同步修正。
                    int pp = qfzPages / ss;
                    int syy = qfzPages % ss;
                    Bitmap[] nImage;
                    int startIndex = 0;
                    for (int i = 0; i < ss; i++)
                    {
                        int tmp = pp;
                        if (i < syy)
                        {
                            tmp++;
                        }
                        if (tmp <= 0) { startIndex += tmp; continue; } // V390：该段无切片跳过（对齐预览），防 subImages 除零
                        nImage = subImages(seamImage, tmp, opt.SeamFirstEnabled, opt.SeamFirstRatio, opt.SeamLastEnabled, opt.SeamLastRatio);
                        foreach (Bitmap nb in nImage) { if (nb != null) seamBitmaps.Add(nb); } // 切片位图登记，finally 统一释放
                        for (int y = 0; y < tmp; y++)
                        {
                            int page = qfzList[startIndex + y];
                            // V1.1.1.5：整页图片（扫描件/OCR件）自动回落章压字，否则章被图片盖住看不见
                            bool underSeam = opt.StampUnderText && !PageCoveredByFullImage(pdfReader, page);
                            if (opt.StampUnderText && !underSeam) underFallback = true;
                            waterMarkContent = underSeam ? pdfStamper.GetUnderContent(page) : pdfStamper.GetOverContent(page);
                            // V1.1.1.8：衬底被整页图片拦截时不再裸回落「章压原文」——那正是用户反馈的
                            // 「公章盖住文字」的直接原因。改为叠加 Multiply 混合模式画章：
                            // 红章油墨与页面正片叠底，黑字在章身下仍清晰可见、白纸处呈红，
                            // 视觉等同真实盖章（文字保持矢量可选），且不依赖 PDF 内部结构。
                            // V1.1.1.14：Multiply 的开启挪到下面 xPos/yPos 算完之后（需要章框做遮挡判定）。
                            // V1.1.1.6 诊断：骑缝章层决策（StampUnderText=true 时期望 UNDER，被整页图片拦截时回落 OVER+Multiply）
                            if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [LAYER-SEAM] page=" + page + " StampUnderText=" + opt.StampUnderText + " → " + (underSeam ? "GetUnderContent(章在原文下)" : "GetOverContent(章压原文) + Multiply(字仍透出)") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                            int rotation = pdfReader.GetPageRotation(page);
                            iTextSharp.text.Rectangle psize = pdfReader.GetPageSize(page);
                            bool rotLand = (rotation == 90 || rotation == 270);
                            float pWidth, pHeight;
                            if (rotLand)
                            {
                                pWidth = psize.Height;
                                pHeight = psize.Width;
                            }
                            else
                            {
                                pWidth = psize.Width;
                                pHeight = psize.Height;
                            }
                            // V1.0.0.32：横向页骑缝章方向映射——现实装订横页"竖起来"与竖页一起盖：
                            // 竖右→横下、竖下→横左、竖左→横上、竖上→横右
                            // V1.0.0.71：横向判定补"真横版"（rotation 0/180 且宽>高，MediaBox 本身横向），只认 rotation 时真横版不映射（用户实测回归）
                            int effWz = opt.WzType;
                            if (rotLand || (!rotLand && psize.Width > psize.Height))
                            {
                                effWz = opt.WzType == 3 ? 0 : opt.WzType == 0 ? 2 : opt.WzType == 2 ? 1 : 3;
                            }
                            Bitmap qfzImage;
                            if (effWz == 3 || effWz == 2)
                            {
                                qfzImage = nImage[y];
                            }
                            else
                            {
                                qfzImage = RotateImg(nImage[y], 90, false);
                                seamBitmaps.Add(qfzImage);   // 旋转副本同样是新位图，一并登记释放
                            }
                            iTextSharp.text.Image image = iTextSharp.text.Image.GetInstance(qfzImage, ImageFormat.Png);
                            float imageW, imageH;
                            image.ScalePercent(sfbl);
                            imageW = image.Width * sfbl / 100f;
                            imageH = image.Height * sfbl / 100f;

                            float xPos = 0, yPos = 0;
                            if (effWz == 3)
                            {
                                xPos = pWidth - imageW;
                                yPos = (pHeight - imageH) * (100 - opt.WzPercent) / 100;
                            }
                            else if (effWz == 2)
                            {
                                xPos = 0;
                                yPos = (pHeight - imageH) * (100 - opt.WzPercent) / 100;
                            }
                            else if (effWz == 1)
                            {
                                // V1.0.0.35：上=贴顶（iText y 向上，左下角 y = 页高-章高）；此前 yPos=0 贴底与预览相反
                                xPos = (pWidth - imageW) * opt.WzPercent / 100;
                                yPos = pHeight - imageH;
                            }
                            else
                            {
                                // V1.0.0.35：下=贴底（iText y 向上，左下角 y = 0）；此前 yPos=pHeight-imageH 贴顶与预览相反
                                xPos = (pWidth - imageW) * opt.WzPercent / 100;
                                yPos = 0;
                            }
                            // V1.1.1.14：骑缝章同样按"章框是否压在页面图绘制框上"逐页复核——
                            // 页面图只铺一部分时 underSeam 会误判，章被盖住后只剩一条。命中则改画上层 + Multiply。
                            bool seamForceOver = false;
                            // V1.1.1.15：非纯文字页（有图片/底块）一律改画上层 + Multiply，保证章不被页面内容盖住
                            if (underSeam && !PageIsTextOnly(pdfReader, page))
                            {
                                seamForceOver = true;
                                waterMarkContent = pdfStamper.GetOverContent(page);
                                underFallback = true;
                            }
                            if (underSeam && rotation != 90 && rotation != 270)
                            {
                                var seamBox = new iTextSharp.text.Rectangle(xPos, yPos, xPos + imageW, yPos + imageH);
                                var seamOpaque = new List<iTextSharp.text.Rectangle>();
                                var seamMask = new List<iTextSharp.text.Rectangle>();
                                CollectPageImageBoxes(pdfReader, page, seamOpaque, seamMask, null);
                                seamOpaque.AddRange(seamMask);
                                seamForceOver = seamForceOver || StampBoxHitByImage(seamOpaque, seamBox);
                                if (seamForceOver)
                                {
                                    waterMarkContent = pdfStamper.GetOverContent(page);
                                    underFallback = true;
                                    if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [LAYER-SEAM-FIX] page=" + page + " 骑缝章框压在页面图上 → 改画 OVER+Multiply" + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                                }
                            }
                            bool seamBlend = opt.StampUnderText && (!underSeam || seamForceOver);
                            if (seamBlend) ApplyMultiplyBlend(waterMarkContent);
                            image.SetAbsolutePosition(xPos, yPos);
                            waterMarkContent.AddImage(image);
                            // V1.1.1.8：本页若走过 Multiply 叠加，画完即还原，避免泄漏到后续内容
                            if (seamBlend) RestoreContentState(waterMarkContent);
                        }
                        startIndex += tmp;
                    }
                }

                // 页面章渲染：预览上实际放置了什么章，生成时就盖什么章
                if (opt.Placements.Count > 0)
                {
                    int totalProcessPages = numberOfPages;
                    for (int page = 1; page <= numberOfPages; page++)
                    {
                        if (pageProgress != null)
                        {
                            pageProgress(Math.Min(page, totalProcessPages), totalProcessPages);
                        }

                        List<StampPlacement> pagePlacements = opt.Placements.ForPage(sourcepath, page).ToList();
                        if (pagePlacements.Count == 0)
                        {
                            continue;
                        }

                        // V1.1.1.5：整页图片（扫描件/OCR件）自动回落章压字，否则章被图片盖住看不见
                        // V1.1.1.15：准入条件收紧为"该页是纯文字/矢量线"。之前只排除"整页被一张图铺满"，
                        // 页面图只铺一部分（扫描件/照片贴在页面上半部、下方留白写落款）时会漏判 → 章走 UNDER →
                        // 被页面图盖住，只剩图片下沿以外的一条，切口是水平直线（用户反馈"第 1 页章缺上半"）。
                        // 现在只要页面上有图片 / 内联图片 / 大面积填充块 / shading 之一，就一律画上层 + Multiply：
                        // 正片叠底的红章压在白底、表格线、图片上都看得见，文字照样透出章身。
                        bool pageTextOnly = PageIsTextOnly(pdfReader, page);
                        bool underPg = opt.StampUnderText && pageTextOnly && !PageCoveredByFullImage(pdfReader, page);
                        if (opt.StampUnderText && !underPg) underFallback = true;
                        waterMarkContent = underPg ? pdfStamper.GetUnderContent(page) : pdfStamper.GetOverContent(page);
                        DiagReportLine("  第" + page + "页 层决策：纯文字页=" + pageTextOnly + " 原文浮于章上=" + opt.StampUnderText
                            + " → 章画在 " + (underPg ? "下层(UNDER，会被页面内容盖住)" : "上层(OVER，压原文)") + "，本章数=" + pagePlacements.Count);
                        // V1.1.1.14：整页判据只回答"有没有一张图铺满整页"。页面图只铺了一部分（扫描件/照片贴在页面上半部、
                        // 下方留白写落款）时它判 false → 章走 UNDER → 章被页面图盖住，只剩图片下沿以外的那一条露出来，
                        // 切口是一条水平直线（用户反馈的"导出后章上半部分没显示"）。这里再按"章的 bbox 是否压在
                        // 页面图绘制框上"逐枚判定：命中就把这一枚改画到上层 + Multiply，视觉上仍是"文字浮于章上"。
                        List<iTextSharp.text.Rectangle> pageOpaqueBoxes = null;
                        List<iTextSharp.text.Rectangle> pageMaskBoxes = null;
                        // V1.1.1.16：无论画哪层都扫一遍（自检报告要写出"这页有哪些图片/底块"），
                        // 只有走 UNDER 时才拿它做"章是否压在框上"的逐枚判定。
                        pageOpaqueBoxes = new List<iTextSharp.text.Rectangle>();
                        pageMaskBoxes = new List<iTextSharp.text.Rectangle>();
                        CollectPageImageBoxes(pdfReader, page, pageOpaqueBoxes, pageMaskBoxes, null);
                        pageOpaqueBoxes.AddRange(pageMaskBoxes);
                        // V1.1.1.8：衬底被整页图片拦截时改用 Multiply 叠加，文字仍透出章身。
                        // 注意：ApplyMultiplyBlend 含 SaveState，必须与 RestoreContentState 成对——
                        // 故放在下面的逐章循环内（每枚章单独开关/还原），不可提到此处每页只开一次，
                        // 否则一页多枚章时 RestoreState 会多于 SaveState，破坏图形状态栈。
                        // V1.1.1.6 诊断：页面章层决策 + 该页叠字/水印框数量（定位"字没浮在章上"是层错还是框没进）
                        if (DiagEnabled) try {
                            int nWm = 0; try { nWm = opt.Watermarks == null ? 0 : opt.Watermarks.Count(b => b != null && (b.Page == 0 || b.Page == page)); } catch { }
                            System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [LAYER-PAGE] page=" + page + " StampUnderText=" + opt.StampUnderText + " 纯文字页=" + pageTextOnly + " 章=" + (underPg ? "UNDER(原文下)" : "OVER(压原文)") + " 本章水印框=" + nWm + " 总框=" + (opt.Watermarks==null?0:opt.Watermarks.Count) + Environment.NewLine, System.Text.Encoding.UTF8);
                        } catch { }
                        int pageRotation = pdfReader.GetPageRotation(page);
                        iTextSharp.text.Rectangle pageSize = pdfReader.GetPageSize(page);

                        foreach (StampPlacement placement in pagePlacements)
                        {
                            using (Bitmap placementBitmap = CreatePlacementBitmap(placement))
                            {
                                iTextSharp.text.Image placementImage = iTextSharp.text.Image.GetInstance(
                                    placementBitmap, ImageFormat.Png);
                                float placementScale = 100f * placement.SizeMm * 72f /
                                    (25.4f * placementBitmap.Width);
                                placementImage.ScalePercent(placementScale);

                                // 随机旋转：位图未旋转（布局尺寸恒定=SizeMm），旋转在输出绘制层用 iText RotationDegrees 完成，
                                // 预览端用 CSS rotate 旋转。V2.4.0.71 方向实证修正：iText RotationDegrees 正角度=PDF y-up 逆时针，
                                // 渲染到屏幕（y-down）为视觉逆时针；CSS rotate 正角度=屏幕顺时针。两端方向相反（同一 θ 视觉差 2θ），
                                // 故输出端取反（-Rotation），使输出与预览视觉一致（ItextVsCssVisualTests 四角度实证）。
                                bool drawRotate = placement.RandomRotation && placement.Rotation != 0;
                                if (drawRotate)
                                {
                                    placementImage.RotationDegrees = -placement.Rotation;
                                }

                                float placementWidth = placementImage.Width * placementScale / 100f;
                                float placementHeight = placementImage.Height * placementScale / 100f;
                                // V2.4.0.64：内容中心 + 旋转后 bbox 钳制（与预览端 stampStyle/拖拽边界同一套公式，两端位置统一）——
                                // 中心比例（或文字章左上区间）→ 随机位移 → 按 bbox 钳中心 → 反推 iText 左下角。
                                // 废弃 V57 三段式（原尺寸钳左下角 + 旋转补偿 + ClampAnchorAfterRotate）：bbox 钳制后旋转角不再出界，
                                // 且无旋转时 bbox=原尺寸与旧逻辑等价（零回归）。
                                float pageW = (pageRotation == 90 || pageRotation == 270) ? pageSize.Height : pageSize.Width;
                                float pageH = (pageRotation == 90 || pageRotation == 270) ? pageSize.Width : pageSize.Height;
                                float centerX = placement.CenterRatio
                                    ? pageW * placement.X
                                    : (pageW - placementWidth) * placement.X + placementWidth / 2f;
                                float centerY = placement.CenterRatio
                                    ? pageH * (1f - placement.Y)
                                    : (pageH - placementHeight) * (1f - placement.Y) + placementHeight / 2f;
                                // 随机位移（mm→PDF点）：放置时已固定随机值，预览与输出一致；
                                // iText 坐标系 y 向上为正，预览坐标系 y 向下为正，故 Y 方向取反。
                                centerX += placement.OffsetXmm * 72f / 25.4f;
                                centerY -= placement.OffsetYmm * 72f / 25.4f;
                                // bbox 钳中心（旋转角度取实际绘制角度；bbox 大于页面时保持原语义不钳）
                                float rotateDeg = drawRotate ? placement.Rotation : 0f;
                                PDFQFZ.Library.StampAnchorClamp.ClampCenterByBBox(ref centerX, ref centerY,
                                    placementWidth, placementHeight, rotateDeg, pageW, pageH);
                                // V2.4.0.70：反推 iText 锚点。实证 iTextSharp SetAbsolutePosition+RotationDegrees
                                // = 旋转后 bbox 左下角落在锚点（Image.GetMatrix 按象限算 CX/CY），旧 AnchorFromCenter
                                // 假设“旋转绕未旋转左下角”在 A≠0 时反推错误导致输出中心偏移（预览 CSS 绕中心，两端不一致）。
                                // 新公式：锚点 = 中心 − (bw/2, bh/2)，A=0 时与旧逻辑逐位一致（零回归）。
                                float placementX, placementY;
                                PDFQFZ.Library.StampAnchorClamp.AnchorFromBBoxCenter(centerX, centerY,
                                    placementWidth, placementHeight, rotateDeg, out placementX, out placementY);
                                // V1.1.1.8：本枚章若走 Multiply 叠加（衬底被整页图片拦截），画完立即还原，
                                // 保证同页后续章与文字水印不受连带正片叠底影响（与 RestoreContentState 成对）
                                // V1.1.1.14：UNDER 模式下再逐枚检查——章框压在页面图绘制框上就被盖住，改画上层。
                                bool stampForceOver = false;
                                if (underPg && pageOpaqueBoxes != null && pageOpaqueBoxes.Count > 0
                                    && pageRotation != 90 && pageRotation != 270)
                                {
                                    float bboxW = Math.Abs(placementWidth * (float)Math.Cos(rotateDeg * Math.PI / 180.0))
                                                + Math.Abs(placementHeight * (float)Math.Sin(rotateDeg * Math.PI / 180.0));
                                    float bboxH = Math.Abs(placementWidth * (float)Math.Sin(rotateDeg * Math.PI / 180.0))
                                                + Math.Abs(placementHeight * (float)Math.Cos(rotateDeg * Math.PI / 180.0));
                                    var stampBox = new iTextSharp.text.Rectangle(centerX - bboxW / 2f, centerY - bboxH / 2f,
                                        centerX + bboxW / 2f, centerY + bboxH / 2f);
                                    stampForceOver = StampBoxHitByImage(pageOpaqueBoxes, stampBox);
                                    DiagReportLine("    章框 (" + stampBox.Left.ToString("0.0") + "," + stampBox.Bottom.ToString("0.0")
                                        + ")-(" + stampBox.Right.ToString("0.0") + "," + stampBox.Top.ToString("0.0")
                                        + ") 压在框上=" + stampForceOver + " 旋转=" + rotateDeg.ToString("0"));
                                    if (stampForceOver)
                                    {
                                        underFallback = true;
                                        if (DiagEnabled) try {
                                            System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [LAYER-PAGE-FIX] page=" + page + " 章框(" + stampBox.Left.ToString("0.0") + "," + stampBox.Bottom.ToString("0.0") + ")-(" + stampBox.Right.ToString("0.0") + "," + stampBox.Top.ToString("0.0") + ") 压在页面图上 → 改画 OVER+Multiply" + Environment.NewLine, System.Text.Encoding.UTF8);
                                        } catch { }
                                    }
                                }
                                PdfContentByte stampContent = stampForceOver ? pdfStamper.GetOverContent(page) : waterMarkContent;
                                bool blendPg = opt.StampUnderText && (!underPg || stampForceOver);
                                if (blendPg) ApplyMultiplyBlend(stampContent);
                                placementImage.SetAbsolutePosition(placementX, placementY);
                                stampContent.AddImage(placementImage);
                                if (blendPg) RestoreContentState(stampContent);
                            }
                        }
                    }
                }

                // V2.4.0.96：文字水印叠加——预览放置的水印框（Watermarks）逐页绘制，与盖章互不干扰
                // （水印在 GetOverContent 上与章同一层，但参数独立存储；无章/无骑缝章时也生效）
                if (opt.Watermarks != null && opt.Watermarks.Count > 0)
                {
                    for (int page = 1; page <= numberOfPages; page++)
                    {
                        List<WatermarkBox> pageBoxes = null;
                        try { pageBoxes = opt.Watermarks.Where(b => b != null && (b.Page == 0 || b.Page == page)).ToList(); }
                        catch { pageBoxes = null; }

                        if (pageBoxes == null || pageBoxes.Count == 0) continue;

                        PdfContentByte wmContent = pdfStamper.GetOverContent(page);
                        // V1.1.1.6 诊断：水印层固定 OVER（原文之上）。StampUnderText=true 时期望章在 UNDER、
                        // 叠字在 OVER，此时章被原文盖住——若用户报"字没浮在章上"多半是此路径，看日志比对。
                        if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [LAYER-WM] page=" + page + " 水印框画在 GetOverContent(原文之上) 框数=" + pageBoxes.Count + (opt.StampUnderText ? " ⚠StampUnderText=true章在UNDER会被原文盖住" : "") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                        int pageRotation = pdfReader.GetPageRotation(page);
                        iTextSharp.text.Rectangle pageSize = pdfReader.GetPageSize(page);
                        float pageW = (pageRotation == 90 || pageRotation == 270) ? pageSize.Height : pageSize.Width;
                        float pageH = (pageRotation == 90 || pageRotation == 270) ? pageSize.Width : pageSize.Height;
                        if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [WM-DIAG] 输出 page=" + page + " 旋转=" + pageRotation + " 交换前WxH=" + pageSize.Width.ToString("F0") + "x" + pageSize.Height.ToString("F0") + " 交换后WxH=" + pageW.ToString("F0") + "x" + pageH.ToString("F0") + " 匹配水印框=" + (pageBoxes==null?0:pageBoxes.Count) + " 框Page字段=" + (pageBoxes!=null && pageBoxes.Count>0 ? string.Join("/", pageBoxes.Select(b=>b.Page.ToString())) : "") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                        foreach (WatermarkBox box in pageBoxes)
                        {
                            try { DrawTextWatermark(wmContent, box, pageW, pageH); }
                            catch (Exception ex)
                            {
                                // 缺陷修复：原实现 catch 后完全静默——字体缺失/文本超长等异常会让水印
                                // 直接消失，界面与日志都没有任何提示，用户只会认为「程序没盖上」。
                                try { log("第 " + page + " 页文字水印绘制失败（已跳过该框）：" + ex.Message); } catch { }
                            }
                        }
                    }
                }

                // V1.1.1.5：整页图片回落提示（衬底会被图片盖住的页已自动改章压字，保证印章可见）
                if (opt.StampUnderText && underFallback)
                    log("提示：检测到页面含图片或底块，已自动改用章压字（正片叠底，文字仍透出章身），保证印章完整可见；纯文字版 PDF 才支持原文浮于章上。");
                WriteDiagReport(outputfilepath);   // V1.1.1.16：输出旁写自检报告
                succeeded = true;   // 成功产出：finally 不再删除该文件
                return true;
            }
            catch (BadPasswordException)
            {
                log("文件《" + Path.GetFileName(inputfilepath) + "》打不开：PDF 密码错误或文件已加密。"); // V1.0.0.79：文件名《》统一
                return false;
            }
            catch (Exception ex)
            {
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "运行组件", "pdfqfz_error.log"), System.DateTime.Now.ToString("HH:mm:ss") + " " + ex.ToString() + "\\r\\n---\\r\\n"); } catch { }
                log("文件《" + Path.GetFileName(inputfilepath) + "》盖章失败：" + ex.Message); // V1.0.0.79：文件名《》统一
                return false;
            }
            finally
            {
                if (savingIndicator != null)
                {
                    savingIndicator(true);
                }

                // 缺陷修复：原实现把三个 Close 串在一个 try 里——Close 抛异常（如磁盘满/文件被占用）时，
                // pdfReader 与 fileStream 永远不会关闭（句柄泄漏、输出文件被锁），
                // 且该异常从 finally 抛出，会把 try 里准备返回的 false 顶掉，调用方拿到的是未知异常。
                Exception closeError = null;
                try { if (pdfStamper != null) pdfStamper.Close(); } catch (Exception ex) { closeError = ex; }
                try { if (pdfReader != null) pdfReader.Close(); } catch { }
                try { if (fileStream != null) fileStream.Close(); } catch { }

                // 骑缝章切片位图统一释放（必须在 stamper 关闭之后——iText 编码时才读位图）
                foreach (Bitmap bmp in seamBitmaps)
                {
                    try { if (bmp != null) bmp.Dispose(); } catch { }
                }
                seamBitmaps.Clear();

                if (savingIndicator != null)
                {
                    savingIndicator(false);
                }

                if (closeError != null)
                {
                    try { log("文件《" + Path.GetFileName(inputfilepath) + "》写盘失败：" + closeError.Message); } catch { }
                }

                // 失败产物清理：原实现只删 0 字节文件，失败时留下「打不开的半成品 PDF」占用输出目录与版本号。
                // 注意只清理「本次真的创建过」的输出文件——否则早退分支（如同路径保护）会误删用户已有文件。
                if (outputCreated && File.Exists(outputfilepath))
                {
                    try
                    {
                        FileInfo fi = new FileInfo(outputfilepath);
                        if (!succeeded || fi.Length == 0)
                        {
                            File.Delete(outputfilepath);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        // ===================== 文字水印（V2.4.0.96） =====================
        private static readonly object WmFontLock = new object();
        private static readonly Dictionary<string, BaseFont> WmFontCache = new Dictionary<string, BaseFont>();

        /// <summary>系统字体路径解析（Windows 字体目录；未知字体回退微软雅黑）。粗体优先专用粗体字库。</summary>
        private static string ResolveWatermarkFontPath(string fontName, bool bold)
        {
            string wf = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\Fonts\";
            string n = string.IsNullOrWhiteSpace(fontName) ? "微软雅黑" : fontName.Trim();
            if (n.IndexOf("雅黑", StringComparison.Ordinal) >= 0 || n.IndexOf("YaHei", StringComparison.OrdinalIgnoreCase) >= 0)
                return bold ? wf + "msyhbd.ttc,0" : wf + "msyh.ttc,0";
            if (n.IndexOf("宋体", StringComparison.Ordinal) >= 0 || n.IndexOf("SimSun", StringComparison.OrdinalIgnoreCase) >= 0)
                return wf + "simsun.ttc,0";
            if (n.IndexOf("黑体", StringComparison.Ordinal) >= 0 || n.IndexOf("SimHei", StringComparison.OrdinalIgnoreCase) >= 0)
                return wf + "simhei.ttf";
            if (n.IndexOf("楷体", StringComparison.Ordinal) >= 0 || n.IndexOf("KaiTi", StringComparison.OrdinalIgnoreCase) >= 0)
                return wf + "simkai.ttf";
            if (n.IndexOf("仿宋", StringComparison.Ordinal) >= 0 || n.IndexOf("FangSong", StringComparison.OrdinalIgnoreCase) >= 0)
                return wf + "simfang.ttf";
            return wf + "msyh.ttc,0";
        }

        private static BaseFont GetWatermarkFont(string fontName, bool bold)
        {
            string path = ResolveWatermarkFontPath(fontName, bold);
            lock (WmFontLock)
            {
                if (WmFontCache.TryGetValue(path, out BaseFont cached)) return cached;
                try
                {
                    BaseFont bf = BaseFont.CreateFont(path, BaseFont.IDENTITY_H, BaseFont.EMBEDDED);
                    WmFontCache[path] = bf;
                    return bf;
                }
                catch
                {
                    // 字体缺失（精简系统）：回退内置 Helvetica（中文丢字形但保证不崩，其余场景正常）
                    BaseFont bf2 = BaseFont.CreateFont(BaseFont.HELVETICA, BaseFont.WINANSI, BaseFont.NOT_EMBEDDED);
                    WmFontCache[path] = bf2;
                    return bf2;
                }
            }
        }

        /// <summary>
        /// 文字水印绘制（对齐 WPF WatermarkCanvas.DrawText / PreviewRenderer.DrawBox 算法）：
        /// 字号 = 框高 × FontScale（超宽按最长行收窄 ×1.05）→ 字距 adv = 字号×(1+ls/100)（下限 0.2）→
        /// 行距 lineH = 字号×(1+LineSpacing/100)（下限 0.5）→ 逐行逐字符矩阵定位，绕框中心旋转（屏幕顺时针→iText 取反）。
        /// 下划线/删除线按旋转后行端点连线；斜体用本地错切近似（iText 无中文斜体字形）。
        /// </summary>
        private static void DrawTextWatermark(PdfContentByte cb, WatermarkBox box, float pageW, float pageH)
        {
            if (box == null) return;
            if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [WM-OUT] DrawTextWatermark pageW=" + pageW.ToString("F1") + " pageH=" + pageH.ToString("F1") + " box.Page=" + box.Page + " X=" + box.X + " Y=" + box.Y + " W=" + box.W + " H=" + box.H + " h0=" + box.H0 + " fontScale=" + box.FontScale + " text=" + (box.Text ?? "").Substring(0, Math.Min(30, (box.Text ?? "").Length)) + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
            string raw = box.Text ?? "";
            string[] rawLines = raw.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            List<string> lines = new List<string>();
            foreach (string l in rawLines) if (!string.IsNullOrEmpty(l)) lines.Add(l);
            if (lines.Count == 0) return;

            float boxWpt = Math.Max(1f, pageW * box.W);
            float boxHpt = Math.Max(1f, pageH * box.H);
            // V2.4.0.350: PDF 水印短边比例字号（与图片引擎 ImageWatermarkEngine.DrawBox V344 同构）——
            //       fs = FsToS × 页面短边。基准页（用户设水印页）数学恒等于原公式（H0 与 FsToS 同源于前端 fs1/dispW/ptW），
            //       旋转页（90/270 交换后 pageH 变小）字号不再随 pageH 缩水——横竖页字号一致（A4 短边均为 595）。
            //       无 FsToS（旧方案/纯后端）fallback 原公式（逐位不变，零回归）。
            float fs = box.FsToS > 0.0001f
                ? box.FsToS * Math.Min(pageW, pageH)
                : (box.H0 > 0.01f ? (pageH * box.H0) : boxHpt) * (box.FontScale > 0.01f ? box.FontScale : 0.8f);
            // V2.4.0.347：换行快照优先——前端 wmCaptureWrapLines（隐藏 div + Range）已按浏览器 CSS 实测换行，
            //        与图片引擎（ImageWatermarkEngine.DrawBox V303）同源：有快照直接用（所见即所得，横竖页一致），
            //        无快照（旧方案/旧数据/纯后端）才用 iText 逐字符测量重排兜底（原逻辑逐位不变，零回归）。
            bool useWrapLines = (box.WrapLines != null && box.WrapLines.Count > 0);
            if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [WM-OUT] useWrapLines=" + useWrapLines + " box.WrapLines.Count=" + (box.WrapLines==null?0:box.WrapLines.Count) + " 快照行=" + (box.WrapLines!=null?string.Join("|", box.WrapLines.Where(l=>!string.IsNullOrEmpty(l)).Take(6).Select(l=>l.Substring(0, Math.Min(12, l.Length)))):"") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
            if (useWrapLines)
            {
                lines.Clear();
                foreach (string l in box.WrapLines) if (!string.IsNullOrEmpty(l)) lines.Add(l);
            }
            else
            {
                // 自动分行：逐字符测量宽度，超过框宽就换行（和前端预览一致）
                BaseFont fontForMeasure = GetWatermarkFont(box.FontName, box.Bold);
                List<string> autoLines = new List<string>();
                foreach (string l in lines)
                {
                    float curW = 0;
                    string curLine = "";
                    foreach (char ch in l)
                    {
                        float cw = fontForMeasure.GetWidth(ch.ToString()) * fs / 1000f;
                        if (box.LetterSpacing > 0) cw += box.LetterSpacing;
                        if (curW > 0 && curW + cw > boxWpt)
                        {
                            autoLines.Add(curLine);
                            curLine = ch.ToString();
                            curW = cw;
                        }
                        else
                        {
                            curLine += ch;
                            curW += cw;
                        }
                    }
                    if (!string.IsNullOrEmpty(curLine)) autoLines.Add(curLine);
                }
                lines = autoLines;
            }
            if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [WM-OUT] fs=" + fs.ToString("F1") + " fsToS=" + box.FsToS.ToString("F6") + " shortEdge=" + Math.Min(pageW, pageH).ToString("F1") + " boxWpt=" + boxWpt.ToString("F1") + " boxHpt=" + boxHpt.ToString("F1") + " lines=" + lines.Count + " firstLine=" + (lines.Count > 0 ? lines[0].Substring(0, Math.Min(20, lines[0].Length)) : "") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
            if (fs < 0.5f) return;

            cb.SaveState();
            bool textOpen = false;
            try
            {
                PdfGState gs = new PdfGState(); // iTextSharp PdfGState 不实现 IDisposable：SaveState/RestoreState 管理，无需 using
                float op = box.Opacity / 100f;
                // 缺陷修复：此前把 0（完全透明）钳到 0.01 → 用户设 0% 实际输出 1% 淡字，
                // 且与图片引擎（允许 0）语义不一致。现在 0 就是 0（完全透明 → 不绘制该框）。
                float fillOpacity = op < 0f ? 0f : (op > 1f ? 1f : op);
                if (fillOpacity <= 0f) return;   // 完全透明的水印不落任何内容
                gs.FillOpacity = fillOpacity;
                gs.StrokeOpacity = fillOpacity; /* V1.0.0.41：下划线/删除线为 stroke 绘制，StrokeOpacity 此前未设置（默认1=不透明），输出透明度与预览不一致；PdfGState 属性为 write-only 故用局部变量 */

                cb.SetGState(gs);
                int rgb = box.ColorArgb & 0xFFFFFF;
                iTextSharp.text.BaseColor wmColor = new iTextSharp.text.BaseColor((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
                cb.SetColorFill(wmColor);    /* V1.0.0.39：PDF文字水印颜色此前未应用到 iText 绘制（恒黑），此处补齐；下划线/删除线同色 */
                cb.SetColorStroke(wmColor);

                BaseFont font = GetWatermarkFont(box.FontName, box.Bold);
                float lineH = fs * Math.Max(0.5f, 1f + box.LineSpacing / 100f);
                float cx = (box.X + box.W / 2f) * pageW;   // 框中心 x（页面系）
                float cyTop = (1f - box.Y) * pageH;        // 框顶 y（iText y-up）
                float cy = cyTop - boxHpt / 2f;            // 框中心 y（y-up）
                float rotDeg = -box.Rotation;              // 屏幕顺时针 → iText y-up 逆时针取反（同章 V2.4.0.71 实证）
                float rad = rotDeg * (float)Math.PI / 180f;
                float cosR = (float)Math.Cos(rad), sinR = (float)Math.Sin(rad);
                float skew = box.Italic ? 0.2f : 0f;
                // 斜体组合矩阵：a=cos, b=sin, c=cos*skew-sin, d=sin*skew+cos（先本地错切再旋转）
                float ma = cosR, mb = sinR, mc = cosR * skew - sinR, md = sinR * skew + cosR;
                float baselineOffset = fs * 0.36f;         // 汉字中心 → 基线偏移（雅黑 ascent/descent 近似 0.36em）
                float lineWid = fs * 0.05f;                // 下划线/删除线宽（WPF 近似）

                cb.BeginText();
                textOpen = true;
                cb.SetFontAndSize(font, fs);
                cb.SetTextMatrix(0, 0);
                // 多行整体垂直居中（对齐前端 flex justify-content:center）
                float totalLinesH = lineH * lines.Count;
                float firstLineCenterY = cyTop - (boxHpt - totalLinesH) / 2f - lineH * 0.5f;
                for (int li = 0; li < lines.Count; li++)
                {
                    string line = lines[li];
                    int n = line.Length;
                    if (n == 0) continue;
                    float lw = 0;
                    float[] charWidths = new float[n];
                    for (int ci = 0; ci < n; ci++) { float cw = font.GetWidth(line[ci].ToString()) * fs / 1000f; if (box.LetterSpacing > 0) cw += box.LetterSpacing; charWidths[ci] = cw; lw += cw; }
                    if (DiagEnabled) try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wm_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " [WM-OUT-LINE] li=" + li + " 行内容=[" + line.Substring(0, Math.Min(16, line.Length)) + "] 字符数=" + n + " lw=" + lw.ToString("F1") + " boxWpt=" + boxWpt.ToString("F1") + " 占比=" + (boxWpt>0?(lw/boxWpt).ToString("F3"):"0") + Environment.NewLine, System.Text.Encoding.UTF8); } catch { }
                    // 未旋转行起点（按对齐；y = 行中心 y-up）
                    float lineStartX0 = box.X * pageW;
                    if (box.Align == 1) lineStartX0 += (boxWpt - lw) / 2f;
                    else if (box.Align == 2) lineStartX0 += (boxWpt - lw);
                    float lineCenterY0 = firstLineCenterY - lineH * li;
                    // 旋转后行起点/终点（下划线/删除线端点）
                    float sx = cx + (lineStartX0 - cx) * cosR - (lineCenterY0 - cy) * sinR;
                    float sy = cy + (lineStartX0 - cx) * sinR + (lineCenterY0 - cy) * cosR;
                    float ex = cx + (lineStartX0 + lw - cx) * cosR - (lineCenterY0 - cy) * sinR;
                    float ey = cy + (lineStartX0 + lw - cx) * sinR + (lineCenterY0 - cy) * cosR;

                    float cx0 = lineStartX0;  // 逐字符累加实际宽度
                    for (int ci = 0; ci < n; ci++)
                    {
                        float chx0 = cx0;  // 逐字符累加实际宽度  // 字符左边缘（SetTextMatrix x 是文本起点，不是中心）
                        float chy0 = lineCenterY0;
                        float dx = chx0 - cx, dy = chy0 - cy;
                        float rx = cx + dx * cosR - dy * sinR;
                        float ry = cy + dx * sinR + dy * cosR;
                        cb.SetTextMatrix(ma, mb, mc, md, rx, ry - baselineOffset);
                        cb.ShowText(new string(line[ci], 1));
                        cx0 += charWidths[ci];
                    }
                    // 下划线（基线下方 0.1em）/删除线（行中心）——按旋转后端点连线
                    if (box.Underline)
                    {
                        float ulY0 = lineCenterY0 - fs * 0.46f;
                        float usx = cx + (lineStartX0 - cx) * cosR - (ulY0 - cy) * sinR;
                        float usy = cy + (lineStartX0 - cx) * sinR + (ulY0 - cy) * cosR;
                        float uex = cx + (lineStartX0 + lw - cx) * cosR - (ulY0 - cy) * sinR;
                        float uey = cy + (lineStartX0 + lw - cx) * sinR + (ulY0 - cy) * cosR;
                        cb.SetLineWidth(lineWid);
                        cb.MoveTo(usx, usy); cb.LineTo(uex, uey); cb.Stroke();
                    }
                    if (box.Strike)
                    {
                        cb.SetLineWidth(lineWid);
                        cb.MoveTo(sx, sy); cb.LineTo(ex, ey); cb.Stroke();
                    }
                }
                cb.EndText();
                textOpen = false;
            }
            finally
            {
                // BT/ET 必须配对：异常发生在 BeginText 之后、EndText 之前时，
                // 内容流会残留一个未闭合的 BT，生成的 PDF 结构非法（阅读器提示「文档已损坏/需要修复」）。
                if (textOpen) { try { cb.EndText(); } catch { } }
                cb.RestoreState();
            }
        }

        // ===================== 图片处理 =====================
        /// <summary>按放置参数生成最终印章位图（去白/透明度/旋转）。供预览叠加与盖章共用。</summary>
        public static Bitmap CreatePlacementBitmap(StampPlacement placement, float scale = 1f)
        {
            // V2.4.0.62：空/无效印章路径抛明确异常，替代 new Bitmap("") 的 "路径的形式不合法" 模糊信息
            if (placement == null || string.IsNullOrWhiteSpace(placement.StampPath) || !System.IO.File.Exists(placement.StampPath))
                throw new InvalidOperationException("印章图片不存在或路径无效：" + (placement == null ? "(空)" : placement.StampPath));
            Bitmap processed = new Bitmap(placement.StampPath);
            // V1.0.0.70：网格专用小图渲染——管线入口先按 scale 缩放（去白/透明度/纹理/旋转都在小图上做），
            // 比"渲染原尺寸再缩小"省下全部像素级处理开销（面积 1/16 → 渲染+编码快约 16 倍）；默认 1f 原尺寸逻辑不变
            if (scale > 0f && scale < 0.999f && processed.Width > 16 && processed.Height > 16)
            {
                int nw = Math.Max(1, (int)Math.Round(processed.Width * scale));
                int nh = Math.Max(1, (int)Math.Round(processed.Height * scale));
                var scaled = new Bitmap(nw, nh);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(processed, 0, 0, nw, nh);
                }
                processed.Dispose();
                processed = scaled;
            }
            if (placement.UseWhiteTransparency)
            {
                Bitmap transparent = WhiteTransparencyHelper.Apply(processed, placement.WhiteTransparencyTolerance);
                processed.Dispose();
                processed = transparent;
            }

            if (placement.Opacity < 100)
            {
                processed = SetImageOpacity(processed, placement.Opacity);
            }

            // 盖章渲染：七维随机质感（明暗/斑块大小/渐变/局部露白/内部斑点/径向压印/整体色偏；
            // 放置时固定种子 → 预览刷新与输出纹理一致）
            if (placement.TextureEnabled
                && (placement.TextureBrightness > 0 || placement.TextureBlob > 0
                    || placement.TextureGradient > 0 || placement.TextureWhite > 0
                    || placement.TextureSpot > 0 || placement.TextureRadial > 0
                    || placement.TextureCast > 0))
            {
                processed = ApplyInkTexture(processed, placement.TextureSeed,
                    placement.TextureBrightness, placement.TextureBlob,
                    placement.TextureGradient, placement.TextureWhite,
                    placement.TextureSpot, placement.TextureRadial,
                    placement.TextureCast,
                    placement.TextureKb, placement.TextureKblob, placement.TextureKgrad,
                    placement.TextureKwhite, placement.TextureKspot,
                    placement.TextureKradial, placement.TextureKcast,
                    scale); // V1.0.0.76：网格小图（scale=0.25）纹理斑点随位图缩放——斑点相对章子比例与单页视图一致
            }

            // 随机旋转的章：位图不旋转（布局尺寸恒定=SizeMm，宽高比不变，杜绝“同一批章有大有小”）；
            // 旋转在绘制层完成：预览用 WPF RenderTransform、输出用 iText RotationDegrees（与原版骑缝章随机旋转一致）。
            // 固定旋转：v2.4.0.76 固定为切边模式（旋转后按原画布宽裁切，章尺寸恒 = SizeMm；不切边选项已删除，两端统一）
            if (placement.Rotation != 0 && !placement.RandomRotation)
            {
                Bitmap rotated = RotateImg(processed, placement.Rotation, true);
                if (!ReferenceEquals(rotated, processed))
                {
                    processed.Dispose();
                }
                processed = rotated;
            }

            return processed;
        }

        private static void CalculateStampPosition(
            int pageRotation,
            iTextSharp.text.Rectangle pageSize,
            float imageWidth,
            float imageHeight,
            float widthRatio,
            float heightRatio,
            bool centerRatio,
            out float x,
            out float y)
        {
            // centerRatio=true（手动/范围页盖章）：印章中心在页面内的比例，超出部分由页面边界自然裁剪；
            // centerRatio=false（按文字盖章）：印章完整在页面内（左上角在"页面减章宽"区间内的比例）
            if (pageRotation == 90 || pageRotation == 270)
            {
                x = centerRatio
                    ? pageSize.Height * widthRatio - imageWidth / 2f
                    : (pageSize.Height - imageWidth) * widthRatio;
                y = centerRatio
                    ? pageSize.Width * heightRatio - imageHeight / 2f
                    : (pageSize.Width - imageHeight) * heightRatio;
            }
            else
            {
                x = centerRatio
                    ? pageSize.Width * widthRatio - imageWidth / 2f
                    : (pageSize.Width - imageWidth) * widthRatio;
                y = centerRatio
                    ? pageSize.Height * heightRatio - imageHeight / 2f
                    : (pageSize.Height - imageHeight) * heightRatio;
            }
        }

        private static Bitmap SetImageOpacity(Bitmap src, int opacity)
        {
            byte alpha = (byte)(opacity * 255 / 100);
            BitmapData data = src.LockBits(new Rectangle(0, 0, src.Width, src.Height),
                                         ImageLockMode.ReadWrite,
                                         PixelFormat.Format32bppArgb);
            try
            {
                byte[] buffer = new byte[data.Stride * data.Height];
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
                for (int i = 3; i < buffer.Length; i += 4)
                {
                    if (buffer[i] != 0) buffer[i] = alpha;
                }
                Marshal.Copy(buffer, 0, data.Scan0, buffer.Length);
            }
            finally
            {
                src.UnlockBits(data);
            }
            return src;
        }

        /// <summary>盖章渲染：五维随机质感。每章以种子确定性派生：明暗幅度(0~上限)、
        /// 斑块大小(0~上限)、渐变方向与幅度(0~上限)、局部露白(0~上限)、内部斑点(0~上限，簇状)，
        /// 组合生成印泥纹理。强度上限已按用户要求整体加倍（100 档 ≈ 手工盖章强效果）。</summary>
        private static Bitmap ApplyInkTexture(Bitmap src, int seed,
            int brightness, int blob, int gradient, int white, int spot,
            int radial, int cast,
            float kb, float kblob, float kgrad, float kwhite, float kspot,
            float kradial, float kcast,
            float scale = 1f) // V1.0.0.76：网格小图 scale=0.25 时斑点像素尺寸/簇数随位图缩放，与单页渲染相对比例一致
        {
            // 分布随机（噪声/方向/斑点位置，固定于本章，与参数无关 → 调参时分布稳定）
            Random distRnd = new Random(seed);
            // 强度 = 本章固化系数(0.85~1.15，±15% 浮动) × 参数上限 → 参数主控、章与章微调
            // 纹理强度增强：每项系数应用非线性增强（增强手工感：大参数时增强更明显，小参数时更自然）
            double amp = Math.Pow(kb * brightness / 100.0, 1.15) * 2.8; // 增强基础 ×2.8，非线性
            double blobLevel = Math.Pow(kblob * blob / 100.0, 1.3);              // 斑块非线性增强
            double gradAmp = Math.Pow(kgrad * gradient / 100.0, 1.25) * 1.5;    // 渐变幅度增强
            double whiteLevel = Math.Pow(kwhite * white / 100.0, 1.2);            // 露白增强
            double radialLevel = Math.Pow(kradial * radial / 100.0, 1.15) * 2.6;  // 径向增强
            double castT = Math.Pow(Math.Abs(cast) / 100.0 * kcast, 1.2);         // 色调非线性
            // 色调：参数 -100~+100，0=原色；负=偏冷(玫红/紫红)、正=偏暖(橘红/橙)；
            // 方向全局一致（同一批印泥同一色调）、幅度按章浮动；红章始终是红，只是冷暖微差
            double hueShift = cast / 100.0 * 20.0;   // 100 档最多偏 20°（HSV 色相）
            if (amp < 0.005 && gradAmp < 0.005 && whiteLevel < 0.005 && spot <= 0
                && radialLevel < 0.005 && castT < 0.005)
            {
                return src;
            }
            int w = src.Width, h = src.Height;
            if (w < 8 || h < 8)
            {
                return src;
            }
            // 低频噪声源：网格固定细碎（w/9），与斑点大小无关（V2.3.2.6 修正：
            // 斑点大小只作用斑点直径，不再放大印泥浓淡不均的斑块尺寸）
            int nw = Math.Max(6, (int)Math.Round(w / 9.0));
            int nh = Math.Max(6, (int)Math.Round(h / 9.0));
            Bitmap noise = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData nd = noise.LockBits(new Rectangle(0, 0, nw, nh),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                byte[] nb = new byte[nd.Stride * nh];
                for (int yy = 0; yy < nh; yy++)
                {
                    for (int xx = 0; xx < nw; xx++)
                    {
                        byte val = (byte)distRnd.Next(256);
                        int i = yy * nd.Stride + xx * 4;
                        nb[i] = val;
                        nb[i + 1] = val;
                        nb[i + 2] = val;
                        nb[i + 3] = 255;
                    }
                }
                Marshal.Copy(nb, 0, nd.Scan0, nb.Length);
            }
            finally
            {
                noise.UnlockBits(nd);
            }
            noise = BoxBlurGray(noise);
            // 放大到章尺寸（双三次 → 大块低频斑块）
            Bitmap bigNoise = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics gn = Graphics.FromImage(bigNoise))
            {
                gn.Clear(Color.Transparent);
                gn.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                gn.DrawImage(noise, 0, 0, w, h);
            }
            noise.Dispose();
            // 渐变方向（种子派生，固定于本章）
            double gradDir = gradient > 0 ? distRnd.NextDouble() * Math.PI * 2.0 : 0.0;
            double gx = Math.Cos(gradDir), gy = Math.Sin(gradDir);
            // 逐像素亮度调制：仅章内像素（alpha>0）生效，章外保持完全透明。
            // 渲染顺序：先画内部斑点（作为底层融入章面）→ 再整体逐像素调制，斑点与章面一体处理、不割裂。
            Bitmap dst = (Bitmap)src.Clone();
            System.Drawing.Imaging.BitmapData d1 = src.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            long sr = 0, sg = 0, sb = 0;
            int scnt = 0;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            byte[] b1 = null;
            int stride1 = d1.Stride;
            try
            {
                b1 = new byte[d1.Stride * h];
                Marshal.Copy(d1.Scan0, b1, 0, b1.Length);
            }
            finally
            {
                src.UnlockBits(d1);
            }
            // 第一遍：扫描章面边界 + 统计平均色（供斑点采样）
            for (int yy = 0; yy < h; yy++)
            {
                int row1 = yy * stride1;
                for (int xx = 0; xx < w; xx++)
                {
                    int i1 = row1 + xx * 4;
                    if (b1[i1 + 3] == 0)
                    {
                        continue;
                    }
                    sr += b1[i1 + 2];   // R（内存序 B,G,R,A）
                    sg += b1[i1 + 1];   // G
                    sb += b1[i1];       // B
                    scnt++;
                    if (xx < minX) minX = xx;
                    if (xx > maxX) maxX = xx;
                    if (yy < minY) minY = yy;
                    if (yy > maxY) maxY = yy;
                }
            }
            // 内部斑点：章形内部随机簇状不规则颗粒（有的连片、有的孤立，模拟印泥颗粒）。
            // 颜色从章内像素随机采样（红章取红系；BGR 通道序已修正，不再发蓝）；
            // 允许落在印章原有红色上；画在章面下方（先画），后续整体调制与章面融为一体。
            if (spot > 0 && scnt > 0 && maxX >= minX && maxY >= minY)
            {
                byte mr = (byte)(sr / scnt);
                byte mg = (byte)(sg / scnt);
                byte mb = (byte)(sb / scnt);
                // 预采样章面颜色（最多 48 个），斑点随机取其一 → 各点颜色略异更真实
                List<Color> inkColors = new List<Color>();
                for (int s = 0; s < 48; s++)
                {
                    int sx = minX + distRnd.Next(maxX - minX + 1);
                    int sy = minY + distRnd.Next(maxY - minY + 1);
                    if (b1[sy * stride1 + sx * 4 + 3] != 0)
                    {
                        inkColors.Add(Color.FromArgb(255,
                            b1[sy * stride1 + sx * 4 + 2],   // R
                            b1[sy * stride1 + sx * 4 + 1],   // G
                            b1[sy * stride1 + sx * 4]));     // B
                    }
                }
                // 斑点密度 = 参数上限 × 本章系数（调参平滑变化、章与章不同）；V2.3.2.5 内部最大值按 60% 档封顶（100 ≈ 原 60 档）
                // V1.0.0.76：簇数 × scale²（面积比）——网格小图与原尺寸密度一致，避免小图斑点过密
                int clusterCount = (int)Math.Round(spot / 100.0 * 297.0 * kspot * scale * scale);
                if (clusterCount < 3) clusterCount = 3;
                // 斑点尺寸（V2.3.2.7）：三三开——1/3 放大（×1~2.5，blob=100）、1/3 不变、1/3 去掉；
                // 大点突出、总数自然减少 1/3、不显密；上限恢复 ×1.5（V2.3.2.5 前水平，且 blobBoost 已移除不会再放大浓淡不均）
                using (Graphics gs = Graphics.FromImage(dst))
                {
                    for (int k = 0; k < clusterCount; k++)
                    {
                        double spotSizeScale;
                        int dice = distRnd.Next(3);
                        if (dice == 0)
                        {
                            spotSizeScale = 1.0 + blobLevel * 2.5 * distRnd.NextDouble();   // V2.3.2.8：放大 1~3.5×（对比更明显）
                        }
                        else if (dice == 1)
                        {
                            spotSizeScale = 1.0;                                            // 不变
                        }
                        else
                        {
                            continue;                                                       // 去掉（不画）
                        }
                        int cx = minX + distRnd.Next(maxX - minX + 1);
                        int cy = minY + distRnd.Next(maxY - minY + 1);
                        // 簇中心必须在章形内部（四方向都能扫描到章面），防止撒到圆章外接方框角落
                        if (!IsInsideStamp(b1, stride1, cx, cy, minX, minY, maxX, maxY))
                        {
                            continue;
                        }
                        int clusterSize = 1 + distRnd.Next(5); // 1~5 个点：孤立或连片
                        // V1.0.0.76：散布随位图缩放（网格小图与原尺寸相对一致）
                        int spread = Math.Max(2, (int)Math.Round(8.0 * spotSizeScale * scale)); // 簇散布
                        for (int j = 0; j < clusterSize; j++)
                        {
                            int ox = cx + distRnd.Next(-spread, spread + 1);
                            int oy = cy + distRnd.Next(-spread, spread + 1);
                            if (ox < 0) ox = 0;
                            if (oy < 0) oy = 0;
                            if (ox >= w) ox = w - 1;
                            if (oy >= h) oy = h - 1;
                            // 偏移点必须在章形内部，避免斑点出界
                            if (!IsInsideStamp(b1, stride1, ox, oy, minX, minY, maxX, maxY))
                            {
                                continue;
                            }
                            // V1.0.0.76：斑点半径随位图缩放（网格小图与原尺寸相对一致）
                            int r = Math.Max(1, (int)Math.Round((1 + distRnd.Next(3)) * spotSizeScale * scale));
                            int al = 100 + distRnd.Next(156);            // 半透明~实色
                            Color cc = inkColors.Count > 0
                                ? inkColors[distRnd.Next(inkColors.Count)]
                                : Color.FromArgb(255, mr, mg, mb);
                            using (SolidBrush br = new SolidBrush(Color.FromArgb(al, cc.R, cc.G, cc.B)))
                            {
                                // 不规则形状：随机 6~9 个顶点的多边形（半径 0.6~1.4r、顶点角度扰动），模拟印泥吸附不均的毛边
                                int verts = 6 + distRnd.Next(4);
                                System.Drawing.PointF[] pts = new System.Drawing.PointF[verts];
                                for (int v = 0; v < verts; v++)
                                {
                                    double ang = 2.0 * Math.PI * v / verts + (distRnd.NextDouble() - 0.5) * 1.2;
                                    double rr = r * (0.45 + distRnd.NextDouble() * 1.25);
                                    pts[v] = new System.Drawing.PointF(
                                        ox + (float)(Math.Cos(ang) * rr),
                                        oy + (float)(Math.Sin(ang) * rr));
                                }
                                gs.FillPolygon(br, pts);
                            }
                        }
                    }
                }
            }
            // 低频噪声整体调制（含斑点区域，斑点与章面一起被处理 → 融为一体）
            System.Drawing.Imaging.BitmapData d2 = dst.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData dn = bigNoise.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            byte[] b2 = new byte[d2.Stride * h];
            Marshal.Copy(d2.Scan0, b2, 0, b2.Length);   // 读入当前像素（含斑点混合色）
            byte[] bn = new byte[dn.Stride * h];
            Marshal.Copy(dn.Scan0, bn, 0, bn.Length);
            try
            {
                // V2.3.2.6：斑点大小不再放大明暗对比（blobBoost 移除），浓淡不均只由 amp 控制
                double maxF = 1.0 + amp + 1.6 * whiteLevel + 0.6 * radialLevel;
                for (int yy = 0; yy < h; yy++)
                {
                    int row2 = yy * d2.Stride, rown = yy * dn.Stride;
                    for (int xx = 0; xx < w; xx++)
                    {
                        int i2 = row2 + xx * 4;
                        byte a = b2[i2 + 3];
                        if (a == 0)
                        {
                            continue;
                        }
                        double n = bn[rown + xx * 4] / 255.0; // 0~1
                        double f = 1.0 + (n - 0.5) * 2.0 * amp;
                        if (gradAmp > 0.0)
                        {
                            double t = (xx - w / 2.0) / w * gx + (yy - h / 2.0) / h * gy;
                            f *= 1.0 - gradAmp * Math.Max(0.0, t + 0.5);
                        }
                        // 局部露白：噪声亮区显著变淡（印泥薄处接近纸色），100 档效果明显
                        if (whiteLevel > 0.004 && n > 1.0 - whiteLevel * 0.85)
                        {
                            f *= 1.0 + 1.6 * whiteLevel * (0.5 + n * 0.5);
                        }
                        // 径向压印：中心不动、边缘平滑渐淡（模拟印泥边缘薄），系数 0.6
                        if (radialLevel > 0.004)
                        {
                            double dxx = (xx - w / 2.0) / (w / 2.0);
                            double dyy = (yy - h / 2.0) / (h / 2.0);
                            double dist = Math.Sqrt(dxx * dxx + dyy * dyy);
                            if (dist > 1.0) dist = 1.0;
                            f *= 1.0 + radialLevel * dist * 0.6;
                        }
                        if (f < 0.02) f = 0.02;
                        if (f > maxF) f = maxF;
                        // 读当前像素（含斑点混合色）整体调制
                        double rr = b2[i2 + 2] * f;
                        double gg = b2[i2 + 1] * f;
                        double bb = b2[i2] * f;
                        // 色调：HSV 色相微偏（正=偏暖/橘红，负=偏冷/玫红），饱和度与明度不变
                        if (castT > 0.004)
                        {
                            HsvShift(ref rr, ref gg, ref bb, hueShift);
                        }
                        b2[i2] = (byte)Math.Max(0, Math.Min(255, (int)bb));
                        b2[i2 + 1] = (byte)Math.Max(0, Math.Min(255, (int)gg));
                        b2[i2 + 2] = (byte)Math.Max(0, Math.Min(255, (int)rr));
                        // alpha 保持（含斑点混合后的透明度）
                    }
                }
                Marshal.Copy(b2, 0, d2.Scan0, b2.Length);
            }
            finally
            {
                dst.UnlockBits(d2);
                bigNoise.UnlockBits(dn);
            }
            src.Dispose();
            bigNoise.Dispose();
            return dst;
        }

        /// <summary>盖章渲染实时预览：对章原图应用当前参数（固定种子 → 斑块分布稳定，仅强度随参数变化）。</summary>
        public static Bitmap RenderTexturePreview(Bitmap src, int seed,
            int brightness, int blob, int gradient, int white, int spot,
            int radial, int cast,
            float kb, float kblob, float kgrad, float kwhite, float kspot,
            float kradial, float kcast)
        {
            return ApplyInkTexture(src, seed, brightness, blob, gradient, white, spot, radial, cast,
                kb, kblob, kgrad, kwhite, kspot, kradial, kcast);
        }

        /// <summary>HSV 色相微偏：模拟印泥色调差异（红章偏橘=暖 / 偏玫红=冷），饱和度与明度不变。
        /// r/g/b 为 0~255 域，dh 为色相偏移角度（正=偏暖、负=偏冷）。</summary>
        private static void HsvShift(ref double r, ref double g, ref double b, double dh)
        {
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double delta = max - min;
            double v = max;
            double s = max > 0 ? delta / max : 0.0;
            double h = 0.0;
            if (delta > 0.0001)
            {
                if (max == r) h = 60.0 * (((g - b) / delta) % 6.0);
                else if (max == g) h = 60.0 * ((b - r) / delta + 2.0);
                else h = 60.0 * ((r - g) / delta + 4.0);
                if (h < 0) h += 360.0;
            }
            h += dh;
            h %= 360.0;
            if (h < 0) h += 360.0;
            double c = v * s;
            double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
            double m = v - c;
            double r1 = 0, g1 = 0, b1 = 0;
            if (h < 60) { r1 = c; g1 = x; }
            else if (h < 120) { r1 = x; g1 = c; }
            else if (h < 180) { g1 = c; b1 = x; }
            else if (h < 240) { g1 = x; b1 = c; }
            else if (h < 300) { r1 = x; b1 = c; }
            else { r1 = c; b1 = x; }
            r = r1 + m;
            g = g1 + m;
            b = b1 + m;
        }

        /// <summary>判定点是否位于章形状内部（四方向扫描均能遇到章面 alpha>0）。
        /// 用于将内部斑点限制在章内空白处，避免撒到圆章外接方框角落等章外区域。</summary>
        private static bool IsInsideStamp(byte[] b1, int stride, int x, int y,
            int minX, int minY, int maxX, int maxY)
        {
            bool left = false;
            for (int xx = x - 1; xx >= minX; xx--)
            {
                if (b1[y * stride + xx * 4 + 3] != 0) { left = true; break; }
            }
            if (!left) return false;
            bool right = false;
            for (int xx = x + 1; xx <= maxX; xx++)
            {
                if (b1[y * stride + xx * 4 + 3] != 0) { right = true; break; }
            }
            if (!right) return false;
            bool top = false;
            for (int yy = y - 1; yy >= minY; yy--)
            {
                if (b1[yy * stride + x * 4 + 3] != 0) { top = true; break; }
            }
            if (!top) return false;
            bool bottom = false;
            for (int yy = y + 1; yy <= maxY; yy++)
            {
                if (b1[yy * stride + x * 4 + 3] != 0) { bottom = true; break; }
            }
            return bottom;
        }

        /// <summary>灰度噪声 3x3 均值模糊（更柔和的低频斑块）。</summary>
        private static Bitmap BoxBlurGray(Bitmap src)
        {
            int w = src.Width, h = src.Height;
            Bitmap dst = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData d1 = src.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            System.Drawing.Imaging.BitmapData d2 = dst.LockBits(new Rectangle(0, 0, w, h),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                byte[] b1 = new byte[d1.Stride * h];
                byte[] b2 = new byte[d2.Stride * h];
                Marshal.Copy(d1.Scan0, b1, 0, b1.Length);
                for (int yy = 0; yy < h; yy++)
                {
                    for (int xx = 0; xx < w; xx++)
                    {
                        int sum = 0, cnt = 0;
                        for (int ky = -1; ky <= 1; ky++)
                        {
                            int ny = yy + ky;
                            if (ny < 0 || ny >= h) continue;
                            for (int kx = -1; kx <= 1; kx++)
                            {
                                int nx = xx + kx;
                                if (nx < 0 || nx >= w) continue;
                                sum += b1[ny * d1.Stride + nx * 4];
                                cnt++;
                            }
                        }
                        byte val = (byte)(sum / cnt);
                        int o = yy * d2.Stride + xx * 4;
                        b2[o] = val;
                        b2[o + 1] = val;
                        b2[o + 2] = val;
                        b2[o + 3] = 255;
                    }
                }
                Marshal.Copy(b2, 0, d2.Scan0, b2.Length);
            }
            finally
            {
                src.UnlockBits(d1);
                dst.UnlockBits(d2);
            }
            src.Dispose();
            return dst;
        }

        private static Bitmap RotateImg(Bitmap bitmap, int angle, bool original = true)
        {
            angle = angle % 360;
            double radian = angle * Math.PI / 180.0;
            double cos = Math.Cos(radian);
            double sin = Math.Sin(radian);
            int w = bitmap.Width;
            int h = bitmap.Height;
            int W = (int)(Math.Max(Math.Abs(w * cos - h * sin), Math.Abs(w * cos + h * sin)));
            int H = (int)(Math.Max(Math.Abs(w * sin - h * cos), Math.Abs(w * sin + h * cos)));

            if (original)
            {
                H = H * w / W;
                W = w;
            }

            Bitmap dsImage = new Bitmap(W, H);
            Graphics g = Graphics.FromImage(dsImage);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            Point Offset = new Point((W - w) / 2, (H - h) / 2);
            Rectangle rect = new Rectangle(Offset.X, Offset.Y, w, h);
            Point center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
            g.TranslateTransform(center.X, center.Y);
            g.RotateTransform(angle);
            g.TranslateTransform(-center.X, -center.Y);
            g.DrawImage(bitmap, rect);
            g.ResetTransform();
            g.Dispose();
            return dsImage;
        }

        /// <summary>均分切片。V1.1.0.3：宽度分配统一走 PDFQFZ.Library.SeamLayoutCalculator.SliceWidths（与预览端完全一致，
        /// 所见即所得）；首/尾章宽可配置，全关=旧逻辑零回归。自章右向左切片。每片保底 1px，源矩形钳制防越界。</summary>
        private static Bitmap[] subImages(Bitmap img, int n, bool firstEnabled, int firstRatio, bool lastEnabled, int lastRatio)
        {
            if (n < 1) return new Bitmap[0]; // V390：防御 n=0 时 (W-w1)/0 除零（段划分已跳过，此处双保险）
            Bitmap[] nImage = new Bitmap[n];
            int H = img.Height;
            int W = img.Width;
            if (n <= 1) { return new Bitmap[] { (Bitmap)img.Clone() }; }

            int[] widths = PDFQFZ.Library.SeamLayoutCalculator.SliceWidths(W, n, firstEnabled, firstRatio, lastEnabled, lastRatio);

            // 从右向左累计切片（对齐旧逻辑）
            int tmpw = W;
            for (int i = 0; i < n; i++)
            {
                int sw = widths[i];
                if (sw > tmpw) sw = tmpw > 0 ? tmpw : 1;
                int srcX = W - tmpw;
                if (srcX < 0) srcX = 0;
                if (srcX > W - sw) srcX = W - sw;
                Bitmap newbitmap = new Bitmap(sw, H);
                Graphics g = Graphics.FromImage(newbitmap);
                g.DrawImage(img, new Rectangle(0, 0, sw, H), new Rectangle(srcX, 0, sw, H), GraphicsUnit.Pixel);
                g.Dispose();
                nImage[i] = newbitmap;
                tmpw = tmpw - sw;
            }
            return nImage;
        }

        // ===================== 转图 / 签名 / 加密 =====================
        public static void ImageToPDF(Bitmap[] bitmaps, float bl, string trageFullName)
        {
            using (iTextSharp.text.Document document = new iTextSharp.text.Document(new iTextSharp.text.Rectangle(0, 0), 0, 0, 0, 0))
            {
                PdfWriter.GetInstance(document, new FileStream(trageFullName, FileMode.Create, FileAccess.ReadWrite));
                document.Open();
                for (int i = 0; i < bitmaps.Length; i++)
                {
                    iTextSharp.text.Image image = iTextSharp.text.Image.GetInstance(bitmaps[i], ImageFormat.Bmp);
                    float Width = image.Width * bl, Height = image.Height * bl;
                    image.ScaleToFit(Width, Height);
                    document.SetPageSize(new iTextSharp.text.Rectangle(0, 0, Width, Height));
                    document.NewPage();
                    document.Add(image);
                }
            }
        }

        /// <summary>PDF 转图片后重新生成 PDF（"合并"输出模式：盖章不可编辑）。
        /// dpi 由输出清晰度档位决定（极高300/高200/标准150/低96/极低72），默认标准 150。
        /// V2.3.2：移除数字签名/PDF密码后，直接重写原文件即可。</summary>
        public static void PDFToiPDF(string pdfPath, int dpi = 150)
        {
            if (dpi < 72) dpi = 72;
            if (dpi > 600) dpi = 600;
            float bl = 72f / dpi;
            Bitmap[] bitmaps = null;
            string renderPath = pdfPath;
            try
            {
                renderPath = PreviewPdfPreparation.CreateAnnotationFlattenedCopy(pdfPath);
                using (IPdfDocumentRenderer pdfRenderer = PdfiumDocumentRenderer.Open(renderPath))
                {
                    bitmaps = new Bitmap[pdfRenderer.PageCount];
                    for (int i = 0; i < pdfRenderer.PageCount; i++)
                    {
                        bitmaps[i] = pdfRenderer.RenderPage(i, dpi);
                    }
                }

                ImageToPDF(bitmaps, bl, pdfPath);
            }
            finally
            {
                if (bitmaps != null)
                {
                    foreach (Bitmap bitmap in bitmaps)
                    {
                        if (bitmap != null) bitmap.Dispose();
                    }
                }
                if (!string.Equals(renderPath, pdfPath, StringComparison.OrdinalIgnoreCase))
                {
                    PreviewPdfPreparation.TryDelete(renderPath);
                }
            }
        }

        /// <summary>V1.0.0.47：解析输出格式集合（逗号/分号分隔，如 "pdf,jpg"）。空或全无效→默认 pdf；去重。</summary>
        public static List<string> ParseOutFormats(string f)
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(f))
            {
                foreach (var part in f.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = part.Trim().ToLowerInvariant();
                    if (p == "pdf" || p == "jpg" || p == "png") { if (!list.Contains(p)) list.Add(p); }
                }
            }
            if (list.Count == 0) list.Add("pdf");
            return list;
        }

        /// <summary>PDF 转图片输出（V1.0.0.46 需求3：输出格式 JPG/PNG；V1.0.0.47 文件夹名带格式标识 xxx_JPG/xxx_PNG 并单页渲染容错）。
        /// 输出规则：outDir 下按 baseName 建同名文件夹，图片按页码命名 p0001.jpg/p0002.jpg…（4 位页码保证 9999+ 页排序不乱）。
        /// 图片质量跟随 dpi（JPG 编码质量固定 90）；渲染展平（含章/水印已合入，等价合并模式产物）。
        /// 返回输出文件完整路径列表（调用方负责删除中间 PDF 并写汇总日志）。</summary>
        public static List<string> PDFToImages(string pdfPath, string outDir, string baseName, int dpi, string format, Action<int, int> imgProgress = null)
        {
            var outputs = new List<string>();
            if (dpi < 72) dpi = 72;
            if (dpi > 600) dpi = 600;
            if (string.IsNullOrWhiteSpace(baseName)) baseName = Path.GetFileNameWithoutExtension(pdfPath);
            bool jpg = string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase);
            if (!jpg && !string.Equals(format, "png", StringComparison.OrdinalIgnoreCase)) jpg = true; // 兜底 jpg
            // V1.0.0.47：文件夹名带格式标识（多格式同出不冲突，用户可辨识内容格式）
            string folder = Path.Combine(outDir, baseName + "_" + (jpg ? "JPG" : "PNG"));
            Directory.CreateDirectory(folder);
            string renderPath = pdfPath;
            try
            {
                renderPath = PreviewPdfPreparation.CreateAnnotationFlattenedCopy(pdfPath);
                using (IPdfDocumentRenderer pdfRenderer = PdfiumDocumentRenderer.Open(renderPath))
                {
                    for (int i = 0; i < pdfRenderer.PageCount; i++)
                    {
                        // V1.0.0.47：单页渲染/保存失败不中断整批（GDI "参数无效" 多为特定页面边缘问题），跳过并继续，返回实际成功列表
                        // V1.0.0.48：outFile 声明在 try 之外（for 内）——C# 中 catch 与 try 声明空间独立，try 内变量 catch 不可见（CS0103）
                        // V1.0.0.49：图片文件名带文件夹全称（folder 名=baseName_JPG/PNG → 文件=baseName_JPG_p0001.jpg），4 位页码保留
                        string outFile = Path.Combine(folder, Path.GetFileName(folder) + "_p" + (i + 1).ToString("D4") + (jpg ? ".jpg" : ".png"));
                        try
                        {
                            using (Bitmap bmp = pdfRenderer.RenderPage(i, dpi))
                            {
                                if (jpg)
                                {
                                    var enc = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                                    using (var ep = new EncoderParameters(1))
                                    {
                                        // V1.0.0.48 根因修复：质量值必须用 (long)90——(byte)/(int) 重载生成的参数类型 GDI+ JPEG 编码器不接受，Save 抛"参数无效"并留下 0 字节文件；图片水印引擎一直用 100L 故从未触发
                                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
                                        bmp.Save(outFile, enc, ep);
                                    }
                                }
                                else
                                {
                                    bmp.Save(outFile, ImageFormat.Png);
                                }
                                outputs.Add(outFile);
                            }
                        }
                        catch (Exception pageEx)
                        {
                            // V1.0.0.48：Save 失败可能在磁盘留下 0 字节残留文件，一并清理避免"坏图"积存
                            try { if (outFile != null && File.Exists(outFile)) { var fi = new FileInfo(outFile); if (fi.Length == 0) File.Delete(outFile); } } catch { }
                            try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "worker_diag.log"), "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] PDFToImages 第 " + (i + 1) + " 页失败：" + pageEx + Environment.NewLine); } catch { }
                        }
                        // V1.0.0.78：图片输出逐张进度（无论成功失败都推进——总数=PDF 页数，失败页同样计数避免停在旧值）
                        if (imgProgress != null) { try { imgProgress(i + 1, pdfRenderer.PageCount); } catch { } }
                    }
                }
                return outputs;
            }
            finally
            {
                if (!string.Equals(renderPath, pdfPath, StringComparison.OrdinalIgnoreCase))
                {
                    PreviewPdfPreparation.TryDelete(renderPath);
                }
            }
        }
    }
}
