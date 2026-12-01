#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Frame.Data
{
    /// <summary>
    /// JSON 序列化抽象。把「存档用哪种 JSON 实现」从业务与存储逻辑中剥离。
    /// </summary>
    /// <remarks>
    /// 之所以要抽象：Unity 内置的 <see cref="UnityEngine.JsonUtility"/> 速度快、
    /// 无需额外依赖，但有明显限制（不支持字典、不支持多态、忽略属性）。
    /// 项目一旦需要这些能力，就得换成 Newtonsoft 之类的实现。
    /// 存档是长期资产，换序列化器不能要求玩家重开档，因此接口必须从一开始就留出来。
    /// <para>
    /// 注意实现<b>不需要</b>处理 null：调用方（<c>SaveService</c>）会在调用前后做空值检查，
    /// 这里的契约只关心「非空对象 → 非空字符串」与「非空字符串 → 非空对象」。
    /// </para>
    /// </remarks>
    public interface IJsonSerializer
    {
        /// <summary>把对象序列化为 JSON 字符串。</summary>
        /// <typeparam name="T">对象类型。</typeparam>
        /// <param name="value">待序列化对象。</param>
        /// <returns>JSON 文本。</returns>
        string Serialize<T>(T value);

        /// <summary>把 JSON 字符串反序列化为对象。</summary>
        /// <typeparam name="T">目标类型。</typeparam>
        /// <param name="json">JSON 文本。</param>
        /// <returns>反序列化结果。</returns>
        T Deserialize<T>(string json);
    }

    /// <summary>
    /// 传统存档加密接口。只提供机密性，<b>不</b>提供完整性保护。
    /// </summary>
    /// <remarks>
    /// 这是兼容旧工程的简化接口：它能防止玩家直接读到存档内容，
    /// 但无法发现密文被篡改——攻击者可以翻转字节，解密后得到一段
    /// 「格式合法但内容随机」的 JSON，进而触发出人意料的业务行为。
    /// <para>
    /// 新代码应优先实现 <see cref="IAuthenticatedSaveCrypto"/>。
    /// 保留该接口只是为了让既有实现类无需改动即可接入框架。
    /// </para>
    /// </remarks>
    public interface ISaveCrypto
    {
        /// <summary>加密明文。</summary>
        /// <param name="plaintext">明文字节。</param>
        /// <returns>密文字节。</returns>
        byte[] Protect(byte[] plaintext);

        /// <summary>解密密文。</summary>
        /// <param name="protectedData">密文字节。</param>
        /// <returns>明文字节。</returns>
        byte[] Unprotect(byte[] protectedData);
    }

    /// <summary>
    /// 认证加密接口。在机密性之外额外提供完整性校验，并能把「上下文」绑定进密文。
    /// </summary>
    /// <remarks>
    /// 重载版本比 <see cref="ISaveCrypto"/> 多两个参数：
    /// <list type="bullet">
    /// <item><c>slot</c>：槽位名。</item>
    /// <item><c>schemaVersion</c>：数据版本。</item>
    /// </list>
    /// 二者作为「关联数据」参与认证但不参与加密。这意味着：
    /// 把 A 槽位的存档拷到 B 槽位、或把版本号改大以绕过迁移，都会导致认证失败。
    /// 这类攻击在传统接口下是完全无法察觉的。
    /// <para>
    /// 继承 <see cref="ISaveCrypto"/> 是为了让调用方只需一次类型判断就能决定用哪套方法，
    /// 同时保证旧的单参调用在认证实现上依然有合理语义（使用空上下文）。
    /// </para>
    /// </remarks>
    public interface IAuthenticatedSaveCrypto : ISaveCrypto
    {
        /// <summary>加密明文，并把槽位与版本号绑定进认证标签。</summary>
        /// <param name="plaintext">明文字节。</param>
        /// <param name="slot">槽位名，不能为空。</param>
        /// <param name="schemaVersion">数据版本，必须大于 0。</param>
        /// <returns>带格式头与认证标签的密文。</returns>
        byte[] Protect(byte[] plaintext, string slot, int schemaVersion);

        /// <summary>校验认证标签并解密密文。</summary>
        /// <param name="protectedData">带格式头与认证标签的密文。</param>
        /// <param name="slot">槽位名，必须与加密时一致。</param>
        /// <param name="schemaVersion">数据版本，必须与加密时一致。</param>
        /// <returns>明文字节。</returns>
        byte[] Unprotect(byte[] protectedData, string slot, int schemaVersion);
    }

    /// <summary>
    /// 基于 AES-CBC + HMAC-SHA256 的认证加密实现（Encrypt-then-MAC 构造）。
    /// </summary>
    /// <remarks>
    /// 载荷布局（全部小端无关，逐字节固定）：
    /// <code>
    /// [0]            格式版本（1 字节）
    /// [1 .. 16]      IV（16 字节，每次加密随机生成）
    /// [17 .. N-32]   AES-256-CBC 密文（PKCS7 填充）
    /// [N-32 .. N]    HMAC-SHA256 标签（32 字节）
    /// </code>
    /// 标签覆盖「格式版本 + IV + 密文」，并额外混入关联数据（槽位名与版本号的拼接）。
    /// <para>
    /// <b>为什么用 Encrypt-then-MAC 而不是先 MAC 后加密</b>：前者可以先验证完整性再解密，
    /// 攻击者无法通过观察解密失败/填充错误的时间差来实施填充预言攻击（padding oracle）；
    /// 后者必须先解密才能验证，天然暴露这类侧信道。
    /// </para>
    /// <para>
    /// <b>职责边界</b>：本类只负责「给定字节，返回可逆的带认证字节」。
    /// 它不知道槽位、文件、JSON 的存在，也不做任何 IO —— 那些属于 <c>SaveService</c>。
    /// 反过来说，<c>SaveService</c> 也不该关心密钥派生与标签计算。
    /// 边界清晰的好处是：换算法（如改 AES-GCM）只需替换本类，
    /// 校验流程、文件布局、迁移逻辑全部不受影响。
    /// </para>
    /// <para>
    /// 实例是线程安全的（内部用锁串行化 Aes 的使用），但持有密钥，
    /// 因此应当与 <c>SaveService</c> 同生命周期，用后必须 <see cref="Dispose"/>。
    /// </para>
    /// </remarks>
    public sealed class AesCbcHmacSaveCrypto : IAuthenticatedSaveCrypto, IDisposable
    {
        /// <summary>当前载荷格式版本。写入首字节，用于将来更换布局时识别旧文件。</summary>
        public const byte FormatVersion = 1;

        /// <summary>IV 长度（AES 分组长度）。</summary>
        public const int IvSize = 16;

        /// <summary>HMAC-SHA256 标签长度。</summary>
        public const int TagSize = 32;

        /// <summary>格式版本 + IV 的头部长度。解密时用于定位密文起点。</summary>
        private const int HeaderSize = 1 + IvSize;

        /// <summary>
        /// 保护加解密与密钥清零的同步锁。
        /// </summary>
        /// <remarks>
        /// 之所以需要它：<see cref="Aes"/> 实例虽然每次新建，但密钥数组是共享的，
        /// 而 <see cref="Dispose"/> 会把密钥清零。若某次加密正在进行时另一个线程调用了 Dispose，
        /// 就会用一把「清零后的密钥」加密，产出一份谁也解不开的存档。
        /// 加锁把「使用密钥」与「销毁密钥」串行化，消除这个竞态。
        /// </remarks>
        private readonly object _gate = new();

        /// <summary>加密密钥（派生自主密钥）。</summary>
        private readonly byte[] _encryptionKey;

        /// <summary>认证密钥（派生自主密钥，与加密密钥不同）。</summary>
        private readonly byte[] _authenticationKey;

        /// <summary>是否已释放，保证 Dispose 幂等。</summary>
        private bool _disposed;

        /// <summary>
        /// 用 32 字节主密钥构造。
        /// </summary>
        /// <param name="key">主密钥，长度必须恰好 32 字节。</param>
        /// <exception cref="ArgumentNullException">key 为 null。</exception>
        /// <exception cref="ArgumentException">key 长度不是 32 字节。</exception>
        /// <remarks>
        /// 主密钥不直接用于任何运算，而是通过两级派生拆成「加密密钥」与「认证密钥」。
        /// 直接复用同一把密钥做 AES 与 HMAC 是经典的密钥重用错误，
        /// 会让两种算法的安全性互相削弱。
        /// <para>
        /// 派生方式是用主密钥构造 <see cref="HMACSHA256"/> 实例，再对固定常量求值——
        /// 这正是 HKDF-Expand 的简化形式，两个常量（0x01 / 0x02）保证两条子密钥彼此独立。
        /// </para>
        /// <para>
        /// 入参先 <c>Clone()</c> 再派生、派生完立即清零克隆体：
        /// 调用方的数组不归本类所有，不能也不该被清零；
        /// 而临时克隆体保存着完整主密钥，必须尽快从内存中抹掉。
        /// 用 <c>finally</c> 保证即使派生抛异常也会清零。
        /// </para>
        /// </remarks>
        public AesCbcHmacSaveCrypto(byte[] key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (key.Length != 32)
                throw new ArgumentException("An AES-CBC/HMAC key must be 32 bytes long.", nameof(key));

            var masterKey = (byte[])key.Clone();
            try
            {
                // 用 HMAC 作为伪随机函数：同一个主密钥 + 不同常量 → 两条互不相关的子密钥。
                using var derivation = new HMACSHA256(masterKey);
                _encryptionKey = derivation.ComputeHash(new[] { (byte)0x01 });
                _authenticationKey = derivation.ComputeHash(new[] { (byte)0x02 });
            }
            finally
            {
                // 无论成功失败都抹掉主密钥副本。
                Array.Clear(masterKey, 0, masterKey.Length);
            }
        }

        /// <summary>
        /// 无上下文加密。使用空槽位与版本 0 作为关联数据。
        /// </summary>
        /// <param name="plaintext">明文字节。</param>
        /// <returns>带格式头与标签的密文。</returns>
        /// <remarks>
        /// 这个重载只为满足 <see cref="ISaveCrypto"/> 而存在。
        /// 由于关联数据恒为空，它<b>不</b>具备「绑定槽位与版本」的能力——
        /// 存档场景应始终使用三参重载。保留它是因为接口继承关系无法省略。
        /// </remarks>
        public byte[] Protect(byte[] plaintext) => ProtectCore(plaintext, string.Empty, 0);

        /// <summary>无上下文解密。关联数据按空槽位与版本 0 计算。</summary>
        /// <param name="protectedData">带格式头与标签的密文。</param>
        /// <returns>明文字节。</returns>
        /// <remarks>
        /// 与单参 <see cref="Protect(byte[])"/> 配对：只有用空上下文加密的数据才能用它解开。
        /// 若误用它解三参加密的数据，标签必然不匹配而抛异常——这正是认证加密的保护效果。
        /// </remarks>
        public byte[] Unprotect(byte[] protectedData) => UnprotectCore(protectedData, string.Empty, 0);

        /// <summary>带上下文加密。槽位与版本号会绑定进认证标签。</summary>
        /// <param name="plaintext">明文字节。</param>
        /// <param name="slot">槽位名，不能为空。</param>
        /// <param name="schemaVersion">数据版本，必须大于 0。</param>
        /// <returns>带格式头与标签的密文。</returns>
        /// <exception cref="ArgumentException">slot 为空。</exception>
        /// <exception cref="ArgumentOutOfRangeException">schemaVersion 不大于 0。</exception>
        public byte[] Protect(byte[] plaintext, string slot, int schemaVersion)
        {
            // 加密侧用 ArgumentException 家族（参数错误），解密侧用 CryptographicException
            // （数据问题），两边的异常语义刻意不同，便于上层区分「我传错了」与「数据坏了」。
            ValidateContext(slot, schemaVersion);
            return ProtectCore(plaintext, slot, schemaVersion);
        }

        /// <summary>带上下文解密。要求槽位与版本号与加密时完全一致。</summary>
        /// <param name="protectedData">带格式头与标签的密文。</param>
        /// <param name="slot">槽位名，必须与加密时一致。</param>
        /// <param name="schemaVersion">数据版本，必须与加密时一致。</param>
        /// <returns>明文字节。</returns>
        /// <exception cref="CryptographicException">上下文无效，或标签校验失败。</exception>
        /// <remarks>
        /// 这里对上下文的检查也抛 <see cref="CryptographicException"/> 而不是参数异常：
        /// 解密路径上的一切失败都应表现为「这份数据不可信」，
        /// 不给攻击者提供「是参数错还是数据错」的区分信号。
        /// </remarks>
        public byte[] Unprotect(byte[] protectedData, string slot, int schemaVersion)
        {
            if (string.IsNullOrEmpty(slot) || schemaVersion <= 0)
                throw new CryptographicException("The authenticated save context is invalid.");
            return UnprotectCore(protectedData, slot, schemaVersion);
        }

        /// <summary>清零两把子密钥。可重复调用。</summary>
        /// <remarks>
        /// 托管堆里的密钥无法保证真正从物理内存消失（GC 可能搬移对象），
        /// 但清零至少能缩短密钥在进程内的存活窗口，降低内存转储泄漏的风险。
        /// 这也是 .NET 加密类型的通行做法。
        /// </remarks>
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                Array.Clear(_encryptionKey, 0, _encryptionKey.Length);
                Array.Clear(_authenticationKey, 0, _authenticationKey.Length);
            }
        }

        /// <summary>加密实现：生成随机 IV、AES-CBC 加密、计算标签、拼装载荷。</summary>
        /// <param name="plaintext">明文字节。</param>
        /// <param name="slot">槽位名（参与关联数据）。</param>
        /// <param name="schemaVersion">数据版本（参与关联数据）。</param>
        /// <returns>完整载荷。</returns>
        /// <remarks>
        /// IV 必须每次随机生成：CBC 模式下固定 IV 会让相同明文产生相同密文，
        /// 攻击者据此就能判断「玩家是否读到了同一个进度」，甚至做重放对比。
        /// <para>
        /// 标签只覆盖「头 + 密文」，不覆盖标签自身——这是 Encrypt-then-MAC 的标准做法。
        /// </para>
        /// </remarks>
        private byte[] ProtectCore(byte[] plaintext, string slot, int schemaVersion)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (plaintext == null)
                    throw new ArgumentNullException(nameof(plaintext));

                // 随机 IV：用密码学安全随机源，不能用 Random。
                var iv = new byte[IvSize];
                RandomNumberGenerator.Fill(iv);
                byte[] ciphertext;
                // 用独立的 Aes 实例（而不是字段复用）：Aes 对象带内部状态，复用容易在并发下出错，
                // 而创建成本相对于磁盘 IO 可以忽略。
                using (var aes = Aes.Create())
                {
                    aes.Mode = CipherMode.CBC;
                    // PKCS7 是 CBC 的标配填充：它同时保证「任意长度明文都能加密」与
                    // 「解密后能可靠地去掉填充」。注意填充的正确性依赖标签校验，
                    // 因此解密侧必须先验标签再解密。
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = _encryptionKey;
                    aes.IV = iv;
                    using var encryptor = aes.CreateEncryptor();
                    ciphertext = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
                }

                // 预分配最终长度：头 + 密文 + 标签。避免后续多次扩容拷贝。
                var authenticatedLength = HeaderSize + ciphertext.Length;
                var result = new byte[authenticatedLength + TagSize];
                // 首字节写格式版本，便于将来更换布局时识别。
                result[0] = FormatVersion;
                Buffer.BlockCopy(iv, 0, result, 1, iv.Length);
                Buffer.BlockCopy(ciphertext, 0, result, HeaderSize, ciphertext.Length);
                // 标签覆盖 [0, authenticatedLength) 区间，即「版本 + IV + 密文」。
                var tag = ComputeTag(result, authenticatedLength, BuildAssociatedData(slot, schemaVersion));
                Buffer.BlockCopy(tag, 0, result, authenticatedLength, tag.Length);
                return result;
            }
        }

        /// <summary>解密实现：校验长度与版本、验证标签、AES-CBC 解密。</summary>
        /// <param name="protectedData">完整载荷。</param>
        /// <param name="slot">槽位名（参与关联数据）。</param>
        /// <param name="schemaVersion">数据版本（参与关联数据）。</param>
        /// <returns>明文字节。</returns>
        /// <exception cref="CryptographicException">长度不足、版本不符或标签校验失败。</exception>
        /// <remarks>
        /// 顺序至关重要：<b>先验标签，再解密</b>。
        /// 若反过来，攻击者就能通过构造畸形密文并观察解密异常的类型/耗时，
        /// 逐步推断出明文内容（填充预言攻击）。
        /// </remarks>
        private byte[] UnprotectCore(byte[] protectedData, string slot, int schemaVersion)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (protectedData == null)
                    throw new ArgumentNullException(nameof(protectedData));
                // 长度与版本的双重前置检查：长度不足时后面按偏移取值会越界，
                // 因此必须在任何算术之前拦下。
                if (protectedData.Length < HeaderSize + TagSize || protectedData[0] != FormatVersion)
                    throw new CryptographicException("The authenticated save payload is invalid.");

                var authenticatedLength = protectedData.Length - TagSize;
                var expectedTag = ComputeTag(protectedData, authenticatedLength, BuildAssociatedData(slot, schemaVersion));
                // 定长时间比较：普通 == 比较会在第一个不同字节处提前返回，
                // 攻击者可通过测量耗时分批猜出正确标签（时序侧信道）。
                if (!FixedTimeEquals(expectedTag, protectedData, authenticatedLength))
                    throw new CryptographicException("The authenticated save payload failed its integrity check.");

                // 标签通过后才复用头部里的 IV，说明这份数据确实是我们加密的那一份。
                var iv = new byte[IvSize];
                Buffer.BlockCopy(protectedData, 1, iv, 0, iv.Length);
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = _encryptionKey;
                aes.IV = iv;
                using var decryptor = aes.CreateDecryptor();
                // 只解密中间那段密文，跳过头与标签。
                return decryptor.TransformFinalBlock(protectedData, HeaderSize, authenticatedLength - HeaderSize);
            }
        }

        /// <summary>
        /// 计算 HMAC-SHA256 标签，输入为「待认证数据 + 关联数据长度（大端 4 字节）+ 关联数据」。
        /// </summary>
        /// <param name="data">原始缓冲区。</param>
        /// <param name="authenticatedLength">缓冲区前多少字节参与认证。</param>
        /// <param name="associatedData">关联数据（槽位 + 版本）。</param>
        /// <returns>32 字节标签。</returns>
        /// <exception cref="OverflowException">认证长度过大导致缓冲区尺寸溢出。</exception>
        /// <remarks>
        /// 关联数据前先写一个 4 字节<b>大端</b>长度前缀，这是必要的：
        /// 若直接拼接 <c>HMAC(ciphertext || slot || version)</c>，
        /// 攻击者可以构造不同的 (槽位, 版本) 组合得到相同拼接结果（例如槽位 <c>"a1"</c>+版本 <c>23</c>
        /// 与槽位 <c>"a12"</c>+版本 <c>3</c>），从而绕过绑定。加上长度前缀就消除了这种歧义。
        /// <para>
        /// 用 <c>checked</c> 算术：长度来自外部数据，溢出时必须抛异常而不是静默回绕，
        /// 否则会分配过小的缓冲区并导致后续写入越界。
        /// </para>
        /// <para>
        /// 先在内存流里组装再一次性哈希，而不是多次 <c>hmac.TransformBlock</c>：
        /// 两者结果等价，但前者更像「对一个完整消息求 MAC」，不易写错。
        /// 数据量本身很小（一个存档），额外的内存拷贝可以忽略。
        /// </para>
        /// </remarks>
        private byte[] ComputeTag(byte[] data, int authenticatedLength, byte[] associatedData)
        {
            using var stream = new MemoryStream(checked(authenticatedLength + sizeof(int) + associatedData.Length));
            stream.Write(data, 0, authenticatedLength);
            // 长度前缀固定 4 字节大端：与平台字节序无关，跨平台存档可互相校验。
            stream.WriteByte((byte)(associatedData.Length >> 24));
            stream.WriteByte((byte)(associatedData.Length >> 16));
            stream.WriteByte((byte)(associatedData.Length >> 8));
            stream.WriteByte((byte)associatedData.Length);
            stream.Write(associatedData, 0, associatedData.Length);
            stream.Position = 0;
            using var hmac = new HMACSHA256(_authenticationKey);
            return hmac.ComputeHash(stream);
        }

        /// <summary>定长时间比较：无论有多少字节不同，耗时都只与长度有关。</summary>
        /// <param name="expected">期望值（本地计算出的标签）。</param>
        /// <param name="actual">实际值所在缓冲区。</param>
        /// <param name="actualOffset">实际值的起始偏移。</param>
        /// <returns>完全相同返回 <c>true</c>。</returns>
        /// <remarks>
        /// 关键在于<b>不能提前 return</b>：先把所有差异按位或累积到 <c>difference</c>，
        /// 循环跑满后才判断。这样耗时不泄露「第几个字节开始不同」。
        /// <para>
        /// 调用方保证 <paramref name="actual"/> 在偏移之后至少有 <c>expected.Length</c> 字节
        /// （长度已在前置检查中确认），因此这里不做边界保护——加了反而会引入分支，
        /// 破坏定长性质。
        /// </para>
        /// </remarks>
        private static bool FixedTimeEquals(byte[] expected, byte[] actual, int actualOffset)
        {
            var difference = 0;
            for (var index = 0; index < expected.Length; index++)
                difference |= expected[index] ^ actual[actualOffset + index];
            return difference == 0;
        }

        /// <summary>校验加密上下文参数（加密路径使用）。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="schemaVersion">数据版本。</param>
        /// <exception cref="ArgumentException">slot 为空。</exception>
        /// <exception cref="ArgumentOutOfRangeException">schemaVersion 不大于 0。</exception>
        /// <remarks>
        /// 版本必须为正：0 或负数会与「无上下文」重载使用的占位值冲突，
        /// 让两套调用路径的关联数据撞车。
        /// </remarks>
        private static void ValidateContext(string slot, int schemaVersion)
        {
            if (string.IsNullOrEmpty(slot))
                throw new ArgumentException("A save slot is required for authenticated encryption.", nameof(slot));
            if (schemaVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(schemaVersion));
        }

        /// <summary>构造关联数据：算法标识 + 槽位 + 版本号。</summary>
        /// <param name="slot">槽位名。</param>
        /// <param name="schemaVersion">数据版本。</param>
        /// <returns>UTF-8 字节。</returns>
        /// <remarks>
        /// 前缀 <c>Frame.Data.AesCbcHmac.v1</c> 是「域分隔」：
        /// 保证即使同一把密钥被其它用途误用，不同用途的消息也不会产生相同的 MAC 输入。
        /// <para>
        /// 拼接用 <c>+</c> 而不做转义是有前提的：长度为前缀已经消除了歧义，
        /// 且槽位名本身受字符白名单限制（不含分隔符）。若将来放宽槽位字符集，
        /// 这里必须改成带长度前缀的编码。
        /// </para>
        /// </remarks>
        private static byte[] BuildAssociatedData(string slot, int schemaVersion)
            => Encoding.UTF8.GetBytes("Frame.Data.AesCbcHmac.v1|" + slot + "|" + schemaVersion);

        /// <summary>已释放则抛出异常，防止使用被清零的密钥。</summary>
        /// <exception cref="ObjectDisposedException">实例已释放。</exception>
        /// <remarks>
        /// 不加这个检查，释放后调用会用全零密钥「成功」加解密，
        /// 产出的存档在别的进程里永远解不开——这种静默错误比直接崩溃危险得多。
        /// </remarks>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(AesCbcHmacSaveCrypto));
        }
    }

    /// <summary>
    /// 基于 Unity <see cref="UnityEngine.JsonUtility"/> 的默认序列化实现。
    /// </summary>
    /// <remarks>
    /// 选它作默认值的理由：零依赖、零配置、在 Unity 各平台（含 IL2CPP）上行为一致，
    /// 且性能优于大多数反射型序列化器。
    /// <para>
    /// 已知限制（使用前必须清楚）：不支持 <see cref="System.Collections.Generic.Dictionary{TKey,TValue}"/>、
    /// 不支持接口/抽象类型的多态序列化、只处理公开字段（忽略属性）、
    /// 不支持 null 与循环引用。存档结构设计需要绕开这些点，
    /// 或改用实现同一接口的第三方序列化器。
    /// </para>
    /// <para>
    /// 无状态，可安全地被多线程共享。
    /// </para>
    /// </remarks>
    public sealed class JsonUtilitySerializer : IJsonSerializer
    {
        /// <summary>序列化为 JSON 文本。</summary>
        /// <typeparam name="T">对象类型。</typeparam>
        /// <param name="value">待序列化对象。</param>
        /// <returns>JSON 文本。</returns>
        /// <exception cref="ArgumentNullException">value 为 null。</exception>
        /// <remarks>
        /// 显式拒绝 null 而不是返回 <c>"null"</c>：
        /// <see cref="UnityEngine.JsonUtility.ToJson(object)"/> 对 null 会静默返回空对象字符串，
        /// 若存档里写进这种东西，读取时会得到一个「字段全默认」的对象，
        /// 从而把玩家进度悄悄重置——必须在写入侧就拦下。
        /// </remarks>
        public string Serialize<T>(T value)
        {
            if (value is null)
                throw new ArgumentNullException(nameof(value));
            return UnityEngine.JsonUtility.ToJson(value);
        }

        /// <summary>从 JSON 文本反序列化。</summary>
        /// <typeparam name="T">目标类型。</typeparam>
        /// <param name="json">JSON 文本。</param>
        /// <returns>反序列化结果。</returns>
        /// <exception cref="ArgumentNullException">json 为空、null 或纯空白。</exception>
        /// <remarks>
        /// 用 <see cref="string.IsNullOrWhiteSpace"/> 而不只是判 null：
        /// 空白字符串在 <see cref="UnityEngine.JsonUtility.FromJson{T}(string)"/> 里
        /// 同样会返回一个默认构造的对象，掩盖上游的编码/解密问题。
        /// </remarks>
        public T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentNullException(nameof(json));
            return UnityEngine.JsonUtility.FromJson<T>(json);
        }
    }
}
