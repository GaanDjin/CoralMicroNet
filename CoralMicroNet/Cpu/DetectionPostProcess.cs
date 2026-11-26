using System;
using System.Collections.Generic;
using CoralMicroNet.Formats;

namespace CoralMicroNet.Cpu
{
    /// <summary>
    /// C# port of TFLite's TFLite_Detection_PostProcess custom op (SSD box decoding + NMS),
    /// following tensorflow/lite/kernels/detection_postprocess.cc so results are bit-for-bit
    /// comparable: stable descending sort, first-max class selection, ">= threshold" filtering.
    /// </summary>
    public sealed class DetectionPostProcess
    {
        public int MaxDetections = 10;
        public int MaxClassesPerDetection = 1;
        public int DetectionsPerClass = 100;
        public int NumClasses;
        public float NmsScoreThreshold;
        public float NmsIouThreshold;
        public float YScale = 10, XScale = 10, HScale = 5, WScale = 5;
        public bool UseRegularNms;

        public static DetectionPostProcess FromCustomOptions(byte[] customOptions)
        {
            var m = FlexRef.Root(customOptions).AsMap();
            var p = new DetectionPostProcess();
            if (m.TryGetValue("max_detections", out var v)) p.MaxDetections = (int)v.AsLong();
            if (m.TryGetValue("max_classes_per_detection", out v)) p.MaxClassesPerDetection = (int)v.AsLong();
            if (m.TryGetValue("detections_per_class", out v)) p.DetectionsPerClass = (int)v.AsLong();
            if (m.TryGetValue("num_classes", out v)) p.NumClasses = (int)v.AsLong();
            if (m.TryGetValue("nms_score_threshold", out v)) p.NmsScoreThreshold = (float)v.AsDouble();
            if (m.TryGetValue("nms_iou_threshold", out v)) p.NmsIouThreshold = (float)v.AsDouble();
            if (m.TryGetValue("y_scale", out v)) p.YScale = (float)v.AsDouble();
            if (m.TryGetValue("x_scale", out v)) p.XScale = (float)v.AsDouble();
            if (m.TryGetValue("h_scale", out v)) p.HScale = (float)v.AsDouble();
            if (m.TryGetValue("w_scale", out v)) p.WScale = (float)v.AsDouble();
            if (m.TryGetValue("use_regular_nms", out v)) p.UseRegularNms = v.AsLong() != 0;
            return p;
        }

        public override string ToString() =>
            $"max_det={MaxDetections} classes/det={MaxClassesPerDetection} num_classes={NumClasses} score>={NmsScoreThreshold} iou>{NmsIouThreshold} " +
            $"scales y={YScale} x={XScale} h={HScale} w={WScale} regular_nms={UseRegularNms}";

        public sealed class Result
        {
            public float[] Boxes;      // [MaxDetections * MaxClassesPerDetection][4] ymin, xmin, ymax, xmax
            public float[] Classes;    // class index, background removed (0 = first real class)
            public float[] Scores;
            public int Count;
        }

        /// <param name="boxEncodings">[numBoxes][4] (ty, tx, th, tw)</param>
        /// <param name="classPredictions">[numBoxes][numClasses + labelOffset]</param>
        /// <param name="anchors">[numBoxes][4] (ycenter, xcenter, h, w)</param>
        public Result Run(float[] boxEncodings, float[] classPredictions, float[] anchors)
        {
            if (UseRegularNms) throw new NotSupportedException("use_regular_nms=1 not implemented yet");

            int numBoxes = anchors.Length / 4;
            int numClassesWithBackground = classPredictions.Length / numBoxes;
            int labelOffset = numClassesWithBackground - NumClasses;

            // ---- decode boxes ----
            var decoded = new float[numBoxes * 4];
            for (int i = 0; i < numBoxes; i++)
            {
                float ay = anchors[i * 4], ax = anchors[i * 4 + 1], ah = anchors[i * 4 + 2], aw = anchors[i * 4 + 3];
                float ty = boxEncodings[i * 4], tx = boxEncodings[i * 4 + 1], th = boxEncodings[i * 4 + 2], tw = boxEncodings[i * 4 + 3];
                float yc = ty / YScale * ah + ay;
                float xc = tx / XScale * aw + ax;
                float hh = 0.5f * (float)Math.Exp(th / HScale) * ah;
                float hw = 0.5f * (float)Math.Exp(tw / WScale) * aw;
                decoded[i * 4] = yc - hh;
                decoded[i * 4 + 1] = xc - hw;
                decoded[i * 4 + 2] = yc + hh;
                decoded[i * 4 + 3] = xc + hw;
            }

            // ---- fast NMS: best class per box, then class-agnostic NMS ----
            int perAnchor = Math.Min(MaxClassesPerDetection, NumClasses);
            var maxScores = new float[numBoxes];
            var topClasses = new int[numBoxes * perAnchor];
            var classIdx = new int[NumClasses];
            for (int b = 0; b < numBoxes; b++)
            {
                int row = b * numClassesWithBackground + labelOffset;
                if (perAnchor == 1)
                {
                    int best = 0;
                    for (int c = 1; c < NumClasses; c++)
                        if (classPredictions[row + c] > classPredictions[row + best]) best = c;
                    topClasses[b] = best;
                }
                else
                {
                    for (int c = 0; c < NumClasses; c++) classIdx[c] = c;
                    StableSortDescending(classIdx, NumClasses, c => classPredictions[row + c]);
                    Array.Copy(classIdx, 0, topClasses, b * perAnchor, perAnchor);
                }
                maxScores[b] = classPredictions[row + topClasses[b * perAnchor]];
            }

            var selected = NmsSingleClass(decoded, maxScores, MaxDetections);

            int outSlots = MaxDetections * perAnchor;
            var r = new Result { Boxes = new float[outSlots * 4], Classes = new float[outSlots], Scores = new float[outSlots] };
            int o = 0;
            foreach (int box in selected)
            {
                for (int k = 0; k < perAnchor; k++)
                {
                    int cls = topClasses[box * perAnchor + k];
                    Array.Copy(decoded, box * 4, r.Boxes, o * 4, 4);
                    r.Classes[o] = cls;
                    r.Scores[o] = classPredictions[box * numClassesWithBackground + labelOffset + cls];
                    o++;
                }
            }
            r.Count = o;
            return r;
        }

        private List<int> NmsSingleClass(float[] boxes, float[] scores, int maxOut)
        {
            var keep = new List<int>();
            for (int i = 0; i < scores.Length; i++) if (scores[i] >= NmsScoreThreshold) keep.Add(i);

            var order = new int[keep.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            StableSortDescending(order, order.Length, i => scores[keep[i]]);

            var active = new bool[keep.Count];
            for (int i = 0; i < active.Length; i++) active[i] = true;
            int numActive = keep.Count;

            var selected = new List<int>();
            for (int i = 0; i < order.Length; i++)
            {
                if (numActive == 0 || selected.Count >= maxOut) break;
                if (!active[i]) continue;
                int bi = keep[order[i]];
                selected.Add(bi);
                active[i] = false; numActive--;
                for (int j = i + 1; j < order.Length; j++)
                {
                    if (!active[j]) continue;
                    if (Iou(boxes, bi, keep[order[j]]) > NmsIouThreshold) { active[j] = false; numActive--; }
                }
            }
            return selected;
        }

        private static float Iou(float[] b, int i, int j)
        {
            float iy0 = b[i * 4], ix0 = b[i * 4 + 1], iy1 = b[i * 4 + 2], ix1 = b[i * 4 + 3];
            float jy0 = b[j * 4], jx0 = b[j * 4 + 1], jy1 = b[j * 4 + 2], jx1 = b[j * 4 + 3];
            float ai = (iy1 - iy0) * (ix1 - ix0), aj = (jy1 - jy0) * (jx1 - jx0);
            if (ai <= 0 || aj <= 0) return 0;
            float ih = Math.Max(Math.Min(iy1, jy1) - Math.Max(iy0, jy0), 0f);
            float iw = Math.Max(Math.Min(ix1, jx1) - Math.Max(ix0, jx0), 0f);
            float inter = ih * iw;
            return inter / (ai + aj - inter);
        }

        /// <summary>Stable sort of indices by key, descending (matches std::stable_sort with '&gt;').</summary>
        private static void StableSortDescending(int[] idx, int n, Func<int, float> key)
        {
            var keys = new float[n];
            for (int i = 0; i < n; i++) keys[i] = key(idx[i]);
            // Merge sort: stable, O(n log n).
            var tmpIdx = new int[n];
            var tmpKey = new float[n];
            for (int width = 1; width < n; width *= 2)
            {
                for (int lo = 0; lo < n; lo += 2 * width)
                {
                    int mid = Math.Min(lo + width, n), hi = Math.Min(lo + 2 * width, n);
                    int a = lo, b = mid, k = lo;
                    while (a < mid && b < hi)
                    {
                        if (keys[b] > keys[a]) { tmpIdx[k] = idx[b]; tmpKey[k++] = keys[b++]; }
                        else { tmpIdx[k] = idx[a]; tmpKey[k++] = keys[a++]; }
                    }
                    while (a < mid) { tmpIdx[k] = idx[a]; tmpKey[k++] = keys[a++]; }
                    while (b < hi) { tmpIdx[k] = idx[b]; tmpKey[k++] = keys[b++]; }
                }
                Array.Copy(tmpIdx, idx, n);
                Array.Copy(tmpKey, keys, n);
            }
        }
    }
}
