#nullable enable

using System;
using System.IO;

namespace Game.Client
{
    /// <summary>
    /// 示例存档数据。演示框架的存档服务如何序列化一个普通的可序列化类。
    /// </summary>
    /// <remarks>
    /// 字段用公开字段而非属性，是为了让 JsonUtility 之类的序列化器能直接读写；
    /// 同时保留一个显式的 <see cref="Validate"/>，用于在「读出来之后、写回去之前」拦截坏数据。
    /// </remarks>
    [Serializable]
    public sealed class SampleProfile
    {
        /// <summary>当前金币余额。</summary>
        public long Coins;

        /// <summary>历史累计赚取的金币，用于演示「不只存当前值」的统计字段。</summary>
        public long TotalEarned;

        /// <summary>校验存档合法性。损坏或被人为篡改的存档应在这里被拒绝。</summary>
        /// <exception cref="InvalidDataException">金币余额或累计收益为负数。</exception>
        public void Validate()
        {
            // 负余额意味着存档损坏或作弊，允许它进入运行时会污染经济系统，必须尽早失败。
            if (Coins < 0)
                throw new InvalidDataException("The sample profile cannot contain a negative coin balance.");
            if (TotalEarned < 0)
                throw new InvalidDataException("The sample profile cannot contain a negative lifetime earnings value.");
        }
    }
}
