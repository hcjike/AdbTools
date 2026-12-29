using System;
using System.Collections.Generic;

namespace AdbTools.FileBrowser
{
    /// <summary>
    /// 文件名自然排序：连续数字按数值比较，1、2、3、4、10、11、12 会按这个顺序排，
    /// 而不是普通字符串比较那样把 10 排在 2 前面。
    /// </summary>
    internal sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new NaturalStringComparer();

        public int Compare(string x, string y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            int i = 0;
            int j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (IsDigit(x[i]) && IsDigit(y[j]))
                {
                    int startX = i;
                    int startY = j;
                    while (i < x.Length && IsDigit(x[i])) i++;
                    while (j < y.Length && IsDigit(y[j])) j++;

                    // 去掉前导零再比数值：位数不同直接定大小，位数相同逐位比较
                    int valueX = startX;
                    int valueY = startY;
                    while (valueX < i - 1 && x[valueX] == '0') valueX++;
                    while (valueY < j - 1 && y[valueY] == '0') valueY++;

                    int digitsX = i - valueX;
                    int digitsY = j - valueY;
                    if (digitsX != digitsY) return digitsX < digitsY ? -1 : 1;

                    int numeric = string.CompareOrdinal(x, valueX, y, valueY, digitsX);
                    if (numeric != 0) return numeric < 0 ? -1 : 1;

                    // 数值相同（如 01 与 1）时前导零少的排前面
                    int zerosX = i - startX;
                    int zerosY = j - startY;
                    if (zerosX != zerosY) return zerosX < zerosY ? -1 : 1;
                }
                else
                {
                    int startX = i;
                    int startY = j;
                    while (i < x.Length && !IsDigit(x[i])) i++;
                    while (j < y.Length && !IsDigit(y[j])) j++;

                    int length = Math.Min(i - startX, j - startY);
                    int text = string.Compare(x, startX, y, startY, length, StringComparison.CurrentCultureIgnoreCase);
                    if (text != 0) return text < 0 ? -1 : 1;

                    // 文本段一方是另一方的前缀时，短的排前面
                    if (i - startX != j - startY) return i - startX < j - startY ? -1 : 1;
                }
            }

            if (i < x.Length) return 1;
            if (j < y.Length) return -1;

            // 忽略大小写后完全相同的名称按序号兜底，保证比较结果稳定
            return string.Compare(x, y, StringComparison.Ordinal);
        }

        private static bool IsDigit(char c)
        {
            return c >= '0' && c <= '9';
        }
    }
}
