#nullable enable

using System;

namespace Frame.UI
{
    /// <summary>
    /// UI 实例缓存的容量与过期配置。
    /// </summary>
    /// <remarks>
    /// 三个参数一起构成「缓存上界」：单键容量防止某一类界面无限堆积，
    /// 全局空闲上限防止多个键各自守规矩但总量失控，空闲过期则解决「界面不再被访问却长期占内存」。
    /// 只留一个上限是不够的：只有单键上限时，界面种类多就能突破内存；只有全局上限时，
    /// 某一种被高频打开的界面会把其他界面全挤出去，造成反复重载。
    /// </remarks>
    public sealed class UIServiceOptions
    {
        /// <summary>同一个实例键下最多缓存几个实例。</summary>
        public int CapacityPerKey = 8;

        /// <summary>全局空闲实例总数上限，超出后按「最久未使用」顺序淘汰。</summary>
        public int MaxIdleInstances = 128;

        /// <summary>空闲实例的存活时长。设为 null 或不大于零表示不按时间淘汰，完全依赖容量上限。</summary>
        public TimeSpan? IdleExpiration = TimeSpan.FromMinutes(5);

        /// <summary>
        /// 校验配置合法性。
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">任一容量小于 1，或过期时长为负数。</exception>
        /// <remarks>
        /// 在 UIService 构造时调用而不是在属性赋值时校验：这是 public 字段，
        /// 无法拦截写入，只能在「真正开始使用前」统一守一道门，避免配置写错后在运行期表现为缓存永不淘汰。
        /// 过期时长允许等于零 —— 那等价于禁用时间维度的淘汰，是合法配置。
        /// </remarks>
        internal void Validate()
        {
            if (CapacityPerKey < 1)
                throw new ArgumentOutOfRangeException(nameof(CapacityPerKey), CapacityPerKey, "CapacityPerKey must be at least 1.");
            if (MaxIdleInstances < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxIdleInstances), MaxIdleInstances, "MaxIdleInstances must be at least 1.");
            if (IdleExpiration < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(IdleExpiration), IdleExpiration, "IdleExpiration cannot be negative.");
        }

        /// <summary>
        /// 复制一份配置。
        /// </summary>
        /// <returns>字段值完全相同的独立副本。</returns>
        /// <remarks>
        /// 必须复制：调用方传进来的是一个可变对象，若直接持有引用，
        /// 外部在运行期改字段就会绕过 <see cref="Validate"/>，让缓存出现非法容量。
        /// 复制后配置在 UIService 生命周期内恒定，行为可预测。
        /// </remarks>
        internal UIServiceOptions Clone()
            => new()
            {
                CapacityPerKey = CapacityPerKey,
                MaxIdleInstances = MaxIdleInstances,
                IdleExpiration = IdleExpiration
            };
    }
}
