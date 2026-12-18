using UnityEngine;

namespace FlightDeckOpsMod
{
    /// <summary>
    /// 贴图小工具（IMGUI 面板与植入原版的面板共用）：
    /// 把**竖着**的甲板俯视图转成**横置**（顺时针 90°，舰体长轴变成横向），过大先降采样。
    /// </summary>
    internal static class DeckOpsTexUtil
    {
        /// <summary>超过这个边长先降采样（面板用不着 2048 ²）。</summary>
        public const int MaxSide = 1600;

        /// <summary>顺时针 90°（老接口，IMGUI 面板用）。</summary>
        public static Texture2D RotateCW(Texture2D src, bool mirrorH = false)
        {
            return Rotate90(src, false, mirrorH);
        }

        /// <summary>
        /// 转 90°；<paramref name="ccw"/> = 逆时针（与顺时针互为 180°，用户觉得图"反了 180 度"时切它）；
        /// <paramref name="mirrorH"/> = 再左右镜像一次（横置方向反了时用）。
        ///
        /// 映射（**改这里必须同步改 `DeckOpsVanillaPanel.WorldToRotPixel`**）：
        ///   顺时针：(u,v) → (h-1-v, u)        逆时针：(u,v) → (v, w-1-u)
        /// </summary>
        public static Texture2D Rotate90(Texture2D src, bool ccw, bool mirrorH = false)
        {
            if (src == null) return null;
            int scale = 1;
            while (Mathf.Max(src.width, src.height) / scale > MaxSide) scale *= 2;
            int w = Mathf.Max(1, src.width / scale), h = Mathf.Max(1, src.height / scale);
            var px = src.GetPixels32();
            int nw = h, nh = w;
            var outPx = new Color32[nw * nh];
            for (int v = 0; v < h; v++)
            {
                for (int u = 0; u < w; u++)
                {
                    int su = u * scale, sv = v * scale;
                    if (su >= src.width || sv >= src.height) continue;
                    Color32 c = px[sv * src.width + su];
                    int nu = ccw ? v : (h - 1 - v);
                    int nv = ccw ? (w - 1 - u) : u;
                    if (mirrorH) nu = (nw - 1) - nu;
                    outPx[nv * nw + nu] = c;
                }
            }
            var tex = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
            tex.SetPixels32(outPx);
            tex.Apply();
            return tex;
        }
    }
}
