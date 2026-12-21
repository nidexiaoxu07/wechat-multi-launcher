using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WxMultiLauncher
{
    static class Program
    {
        // 每次启动时从 Weixin.dll 自动定位以下偏移，微信小版本更新后无需重新编译
        static long MUTEX_NAME_OFFSET;
        static long GLOBAL_CONFIG_OFFSET;
        static long HOST_REDIRECT_OFFSET;
        static long HOOK_OFFSET;

        const uint PROCESS_VM_READ = 0x0010;
        const uint PROCESS_QUERY_INFORMATION = 0x0400;
        const uint MEM_COMMIT = 0x1000;
        const uint MEM_RESERVE = 0x2000;
        const uint MEM_RELEASE = 0x8000;
        const uint PAGE_EXECUTE_READWRITE = 0x40;
        const uint CREATE_SUSPENDED = 0x00000004;
        const uint WAIT_OBJECT_0 = 0;
        const uint INFINITE = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Explicit, Size = 0x4D0)]
        struct CONTEXT64
        {
            [FieldOffset(0x30)] public uint ContextFlags;
            [FieldOffset(0x44)] public uint EFlags;
            [FieldOffset(0x98)] public ulong Rsp;
            [FieldOffset(0xF8)] public ulong Rip;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetThreadContext(IntPtr hThread, IntPtr lpContext);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetThreadContext(IntPtr hThread, IntPtr lpContext);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint SuspendThread(IntPtr hThread);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessW(string lpApplicationName, StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
            uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr lpAddress, IntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualFree(IntPtr lpAddress, IntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, IntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, IntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, IntPtr dwStackSize,
            IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out uint lpThreadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
        static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetProcAddress")]
        static extern IntPtr GetProcAddressOrdinal(IntPtr hModule, IntPtr ordinal);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenMutexW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

        static void Dbg(string msg)
        {
            // 发行版不写任何日志或附加文件
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        static void Fail(string msg)
        {
            Dbg("FAIL: " + msg);
            MessageBox.Show(msg, "微信多开启动器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Environment.Exit(1);
        }

        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                Fail("启动失败：\r\n" + ex.Message);
            }
        }

        static void Run(string[] args)
        {
            Dbg("Run start");
            string exePath = FindWeixinExe(args);
            string baseDir = Path.GetDirectoryName(exePath);
            string version = "0";
            try
            {
                version = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
            }
            catch { }
            if (string.IsNullOrEmpty(version)) version = "未知版本";
            string coreDll = Path.Combine(Path.Combine(baseDir, version), "Weixin.dll");
            if (!File.Exists(coreDll))
            {
                string latest = FindLatestCoreDll(baseDir);
                if (latest != null) coreDll = latest;
            }
            if (!File.Exists(coreDll))
            {
                Fail("找不到与当前微信版本对应的 Weixin.dll，无法启动。");
                return;
            }

            try
            {
                ResolveOffsets(coreDll);
            }
            catch (Exception ex)
            {
                Fail("当前微信版本为 " + version + "，无法自动识别它的内部结构。\r\n" + ex.Message + "\r\n请在项目 Issues 反馈当前微信版本号。");
                return;
            }

            int desired = ParseDesiredIndex(args);
            int index = ChooseIndex(desired);
            if (index == -2)
            {
                Fail("第 " + desired + " 号微信已经在运行了。\r\n请先关掉那个窗口，或用另一个号的启动快捷方式。");
                return;
            }
            if (index < 0)
            {
                Fail("最多支持同时打开 9 个微信实例，请先关闭不用的微信窗口。");
                return;
            }

            byte[] peImage = LoadEmbeddedDll();

            STARTUPINFO si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
            PROCESS_INFORMATION pi;
            bool ok = CreateProcessW(exePath, null, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED,
                IntPtr.Zero, baseDir, ref si, out pi);
            Dbg("CreateProcess ok=" + ok);
            if (!ok)
            {
                throw new Exception("创建微信进程失败，错误码 " + Marshal.GetLastWin32Error());
            }

            try
            {
                Dbg("pid=" + pi.dwProcessId + " injecting");
                InjectAndPatch(pi.hProcess, pi.hThread, peImage, index);
                Dbg("inject done");
                Stopwatch swResume = Stopwatch.StartNew();
                uint resumePrev = ResumeThread(pi.hThread);
                swResume.Stop();
                Dbg("resume returned=" + resumePrev + " in " + swResume.ElapsedMilliseconds + "ms");
                if (resumePrev == 0xFFFFFFFF)
                {
                    throw new Exception("恢复微信主线程失败，错误码 " + Marshal.GetLastWin32Error());
                }
            }
            catch
            {
                try { TerminateProcess(pi.hProcess, 1); } catch { }
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                throw;
            }

            Dbg("resumed");
            System.Threading.Thread.Sleep(1500);
            uint ec; GetExitCodeProcess(pi.hProcess, out ec);
            Dbg("after 1.5s process exit code=0x" + ec.ToString("X8"));
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }

        struct PeSection
        {
            public string Name;
            public uint VirtualSize;
            public uint VirtualAddress;
            public uint RawSize;
            public uint RawPointer;
        }

        static string FindLatestCoreDll(string baseDir)
        {
            string best = null;
            Version bestVer = null;
            try
            {
                string[] dirs = Directory.GetDirectories(baseDir);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string f = Path.Combine(dirs[i], "Weixin.dll");
                    if (!File.Exists(f)) continue;
                    Version v = null;
                    Version.TryParse(Path.GetFileName(dirs[i]), out v);
                    if (best == null || (v != null && (bestVer == null || v > bestVer)))
                    {
                        best = f;
                        bestVer = v;
                    }
                }
            }
            catch { }
            return best;
        }

        static PeSection FindSection(PeSection[] sections, string name)
        {
            for (int i = 0; i < sections.Length; i++)
            {
                if (sections[i].Name == name) return sections[i];
            }
            throw new Exception("Weixin.dll 缺少 " + name + " 节。");
        }

        static long RawToRva(PeSection[] sections, long rawOffset)
        {
            for (int i = 0; i < sections.Length; i++)
            {
                PeSection s = sections[i];
                if (rawOffset >= s.RawPointer && rawOffset < (long)s.RawPointer + s.RawSize)
                {
                    return (long)s.VirtualAddress + (rawOffset - s.RawPointer);
                }
            }
            throw new Exception("Weixin.dll 文件偏移转换失败。");
        }

        static int FindUniqueInSection(byte[] data, PeSection section, byte[] pattern, string label)
        {
            int start = (int)section.RawPointer;
            int end = (int)(section.RawPointer + section.RawSize) - pattern.Length;
            int hit = -1;
            int count = 0;
            for (int i = start; i <= end; i++)
            {
                if (data[i] != pattern[0]) continue;
                int j = 1;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length)
                {
                    hit = i;
                    count++;
                    if (count > 1) break;
                }
            }
            if (count != 1)
            {
                throw new Exception("定位 " + label + " 失败（匹配到 " + count + " 处）。");
            }
            return hit;
        }

        static void ResolveOffsets(string dllPath)
        {
            byte[] data = File.ReadAllBytes(dllPath);
            try
            {
                if (data.Length < 0x100) throw new Exception("Weixin.dll 文件不完整。");
                int peOff = BitConverter.ToInt32(data, 0x3C);
                if (peOff <= 0 || peOff + 24 >= data.Length) throw new Exception("Weixin.dll 的 PE 头无效。");
                int nsec = BitConverter.ToUInt16(data, peOff + 6);
                int optSize = BitConverter.ToUInt16(data, peOff + 20);
                int secOff = peOff + 24 + optSize;
                PeSection[] sections = new PeSection[nsec];
                for (int i = 0; i < nsec; i++)
                {
                    int o = secOff + i * 40;
                    if (o + 40 > data.Length) throw new Exception("Weixin.dll 的节表无效。");
                    PeSection s = new PeSection();
                    s.Name = Encoding.ASCII.GetString(data, o, 8).TrimEnd('\0');
                    s.VirtualSize = BitConverter.ToUInt32(data, o + 8);
                    s.VirtualAddress = BitConverter.ToUInt32(data, o + 12);
                    s.RawSize = BitConverter.ToUInt32(data, o + 16);
                    s.RawPointer = BitConverter.ToUInt32(data, o + 20);
                    sections[i] = s;
                }

                PeSection rdata = FindSection(sections, ".rdata");
                PeSection text = FindSection(sections, ".text");

                byte[] mutexPat = Encoding.Unicode.GetBytes("XWeChat_App_Instance_Identity_Mutex_Name\0");
                byte[] globalPat = Encoding.ASCII.GetBytes("global_config\0");
                byte[] hostPat = Encoding.ASCII.GetBytes("/host-redirect.xml\0");

                int mutOff = FindUniqueInSection(data, rdata, mutexPat, "互斥量名称");
                int globOff = FindUniqueInSection(data, rdata, globalPat, "配置文件名称");
                int hostOff = FindUniqueInSection(data, rdata, hostPat, "重定向配置名称");

                long mutexRva = RawToRva(sections, mutOff);
                long globalRva = RawToRva(sections, globOff);
                long hostRva = RawToRva(sections, hostOff);

                // 找到代码中调用单实例互斥量名称的 LEA 指令
                long refRva = -1;
                long textStart = text.RawPointer;
                long textEnd = (long)text.RawPointer + text.RawSize - 7;
                for (long i = textStart; i <= textEnd; i++)
                {
                    if (data[i] != 0x48 || data[i + 1] != 0x8D) continue;
                    byte modrm = data[i + 2];
                    if ((modrm & 0xC7) != 0x05) continue;
                    int disp = BitConverter.ToInt32(data, (int)i + 3);
                    long insRva = (long)text.VirtualAddress + (i - text.RawPointer);
                    if (insRva + 7 + disp == mutexRva)
                    {
                        refRva = insRva;
                        break;
                    }
                }
                if (refRva < 0) throw new Exception("未找到单实例检查函数的代码引用。");

                // 在该函数内寻找收尾序列 pop rdi; pop rsi; pop rbp; ret，hook 取 pop rbp 这一字节
                long scanStart = (long)text.RawPointer + (refRva - text.VirtualAddress);
                long scanEnd = Math.Min(scanStart + 0x2000, (long)text.RawPointer + text.RawSize - 4);
                long hookRva = -1;
                for (long j = scanStart; j <= scanEnd; j++)
                {
                    if (data[j] == 0x5F && data[j + 1] == 0x5E && data[j + 2] == 0x5D && data[j + 3] == 0xC3)
                    {
                        hookRva = (long)text.VirtualAddress + (j - text.RawPointer) + 2;
                        break;
                    }
                }
                if (hookRva < 0) throw new Exception("未找到单实例检查函数的收尾位置。");

                MUTEX_NAME_OFFSET = mutexRva;
                GLOBAL_CONFIG_OFFSET = globalRva;
                HOST_REDIRECT_OFFSET = hostRva;
                HOOK_OFFSET = hookRva;
            }
            finally
            {
                data = null;
            }
        }

        static string FindWeixinExe(string[] args)
        {
            if (args != null && args.Length > 0 && File.Exists(args[0]))
            {
                return Path.GetFullPath(args[0]);
            }

            string installPath = null;
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Tencent\Weixin", "InstallPath", null);
                if (v != null) installPath = v.ToString();
            }
            catch { }

            if (!string.IsNullOrEmpty(installPath))
            {
                string p = Path.Combine(installPath, "Weixin.exe");
                if (File.Exists(p)) return p;
            }

            string[] candidates = new string[]
            {
                @"D:\聊天\Weixin\Weixin.exe",
                @"C:\Program Files\Tencent\Weixin\Weixin.exe",
                @"C:\Program Files (x86)\Tencent\Weixin\Weixin.exe"
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            Fail("找不到微信主程序 Weixin.exe。");
            return null;
        }

        static int ParseDesiredIndex(string[] args)
        {
            if (args == null) return 0;
            for (int i = 0; i < args.Length; i++)
            {
                int v;
                if (int.TryParse(args[i], out v) && v >= 1 && v <= 9) return v;
            }
            return 0;
        }

        static int ChooseIndex(int desired)
        {
            bool[] used = new bool[10];
            try
            {
                Process[] ps = Process.GetProcessesByName("Weixin");
                for (int i = 0; i < ps.Length; i++)
                {
                    try
                    {
                        IntPtr moduleBase = IntPtr.Zero;
                        foreach (ProcessModule m in ps[i].Modules)
                        {
                            if (m.ModuleName.Equals("Weixin.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                moduleBase = m.BaseAddress;
                                break;
                            }
                        }
                        if (moduleBase == IntPtr.Zero) continue;
                        IntPtr h = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, ps[i].Id);
                        if (h == IntPtr.Zero) continue;
                        try
                        {
                            byte[] b = ReadBytes(h, Add(moduleBase, GLOBAL_CONFIG_OFFSET), 1);
                            if (b[0] >= (byte)'1' && b[0] <= (byte)'9') used[b[0] - (byte)'0'] = true;
                        }
                        finally { CloseHandle(h); }
                    }
                    catch { }
                }
            }
            catch { }

            for (int i = 1; i <= 9; i++)
            {
                string mutexName = "XWeChat_App_Instance_Ident" + i.ToString() + "ty_Mutex_Name";
                IntPtr h = OpenMutexW(0x00100000, false, mutexName);
                if (h != IntPtr.Zero)
                {
                    used[i] = true;
                    CloseHandle(h);
                }
            }

            if (desired > 0)
            {
                if (used[desired]) return -2;
                return desired;
            }

            for (int i = 1; i <= 9; i++)
            {
                if (!used[i]) return i;
            }
            return -1;
        }

        static byte[] LoadEmbeddedDll()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream("MutiWeixinDll.gz"))
            {
                if (s == null) throw new Exception("启动器资源缺失");
                using (GZipStream gz = new GZipStream(s, CompressionMode.Decompress))
                using (MemoryStream ms = new MemoryStream())
                {
                    gz.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        static void InjectAndPatch(IntPtr hProcess, IntPtr hThread, byte[] pe, int index)
        {
            int peOff = BitConverter.ToInt32(pe, 0x3C);
            int numSections = BitConverter.ToUInt16(pe, peOff + 6);
            int optSize = BitConverter.ToUInt16(pe, peOff + 20);
            int optOff = peOff + 24;
            uint sizeOfImage = BitConverter.ToUInt32(pe, optOff + 56);
            uint sizeOfHeaders = BitConverter.ToUInt32(pe, optOff + 60);
            uint entryRva = BitConverter.ToUInt32(pe, optOff + 16);
            long preferredBase = BitConverter.ToInt64(pe, optOff + 24);
            uint importRva = BitConverter.ToUInt32(pe, optOff + 112 + 1 * 8);
            uint pdataRva = BitConverter.ToUInt32(pe, optOff + 112 + 3 * 8);
            uint pdataSize = BitConverter.ToUInt32(pe, optOff + 112 + 3 * 8 + 4);
            uint relocRva = BitConverter.ToUInt32(pe, optOff + 112 + 5 * 8);
            uint relocSize = BitConverter.ToUInt32(pe, optOff + 112 + 5 * 8 + 4);
            int sectOff = optOff + optSize;

            IntPtr scratch = VirtualAllocEx(hProcess, IntPtr.Zero, new IntPtr(0x4000), MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (scratch == IntPtr.Zero) throw new Exception("远程内存分配失败，错误码 " + Marshal.GetLastWin32Error());

            try
            {
                IntPtr localKernel32 = GetModuleHandleW("kernel32.dll");
                IntPtr loadLibraryAddr = GetProcAddress(localKernel32, "LoadLibraryW");
                if (loadLibraryAddr == IntPtr.Zero) throw new Exception("无法取得 LoadLibraryW 地址");

                IntPtr remoteBase = VirtualAllocEx(hProcess, new IntPtr(preferredBase), new IntPtr((int)sizeOfImage), MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                if (remoteBase == IntPtr.Zero)
                {
                    remoteBase = VirtualAllocEx(hProcess, IntPtr.Zero, new IntPtr((int)sizeOfImage), MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
                }
                if (remoteBase == IntPtr.Zero) throw new Exception("映射 DLL 内存失败，错误码 " + Marshal.GetLastWin32Error());

                long delta = remoteBase.ToInt64() - preferredBase;
                byte[] mapped = new byte[sizeOfImage];
                int headerCopy = (int)Math.Min(sizeOfHeaders, (uint)Math.Min(pe.Length, mapped.Length));
                Buffer.BlockCopy(pe, 0, mapped, 0, headerCopy);

                for (int i = 0; i < numSections; i++)
                {
                    int sh = sectOff + i * 40;
                    uint va = BitConverter.ToUInt32(pe, sh + 12);
                    uint rawSize = BitConverter.ToUInt32(pe, sh + 16);
                    uint rawPtr = BitConverter.ToUInt32(pe, sh + 20);
                    int max = mapped.Length - (int)va;
                    if (max <= 0) continue;
                    int copyLen = (int)Math.Min((ulong)rawSize, (ulong)max);
                    if ((long)rawPtr + copyLen > pe.Length)
                    {
                        copyLen = Math.Max(0, pe.Length - (int)rawPtr);
                    }
                    if (copyLen > 0) Buffer.BlockCopy(pe, (int)rawPtr, mapped, (int)va, copyLen);
                }

                if (delta != 0)
                {
                    ApplyRelocations(mapped, relocRva, relocSize, delta);
                }

                ResolveImports(hProcess, hThread, scratch, loadLibraryAddr, mapped, importRva);

                IntPtr written;
                if (!WriteProcessMemory(hProcess, remoteBase, mapped, new IntPtr(mapped.Length), out written))
                {
                    throw new Exception("写入 DLL 镜像失败，错误码 " + Marshal.GetLastWin32Error());
                }

                if (pdataRva != 0 && pdataSize >= 12)
                {
                    IntPtr rtlAdd = GetProcAddress(localKernel32, "RtlAddFunctionTable");
                    if (rtlAdd != IntPtr.Zero)
                    {
                        CallRtlAddFunctionTable(hProcess, hThread, scratch, rtlAdd, Add(remoteBase, pdataRva), (int)(pdataSize / 12), remoteBase.ToInt64());
                    }
                }

                IntPtr entryAddr = Add(remoteBase, entryRva);
                IntPtr dllMainResult = CallDllMain(hProcess, hThread, scratch, remoteBase, entryAddr);
                if (dllMainResult == IntPtr.Zero)
                {
                    throw new Exception("初始化多开模块失败");
                }

                IntPtr setFunc = Add(remoteBase, 0x1290);
                IntPtr setResult = CallSetInstanceOffset(hProcess, hThread, scratch, setFunc, index,
                    MUTEX_NAME_OFFSET, GLOBAL_CONFIG_OFFSET, HOST_REDIRECT_OFFSET, HOOK_OFFSET);
                if (setResult == IntPtr.Zero)
                {
                    throw new Exception("应用偏移配置失败");
                }
            }
            finally
            {
                VirtualFreeEx(hProcess, scratch, IntPtr.Zero, MEM_RELEASE);
            }
        }

        static void ApplyRelocations(byte[] mapped, uint relocRva, uint relocSize, long delta)
        {
            if (relocRva == 0 || relocSize == 0) return;
            int pos = (int)relocRva;
            int end = Math.Min(mapped.Length, pos + (int)relocSize);
            while (pos + 8 <= end)
            {
                uint pageRva = BitConverter.ToUInt32(mapped, pos);
                uint blockSize = BitConverter.ToUInt32(mapped, pos + 4);
                if (blockSize < 8) break;
                int count = (int)((blockSize - 8) / 2);
                for (int i = 0; i < count; i++)
                {
                    int entryOff = pos + 8 + i * 2;
                    if (entryOff + 2 > end) break;
                    ushort e = BitConverter.ToUInt16(mapped, entryOff);
                    int type = e >> 12;
                    int off = e & 0xFFF;
                    int target = (int)pageRva + off;
                    if (type == 10 && target + 8 <= mapped.Length)
                    {
                        long v = BitConverter.ToInt64(mapped, target) + delta;
                        byte[] b = BitConverter.GetBytes(v);
                        Buffer.BlockCopy(b, 0, mapped, target, 8);
                    }
                    else if (type == 3 && target + 4 <= mapped.Length)
                    {
                        int v = BitConverter.ToInt32(mapped, target) + (int)delta;
                        byte[] b = BitConverter.GetBytes(v);
                        Buffer.BlockCopy(b, 0, mapped, target, 4);
                    }
                }
                pos += (int)blockSize;
            }
        }

        static void ResolveImports(IntPtr hProcess, IntPtr hThread, IntPtr scratch, IntPtr loadLibraryAddr, byte[] mapped, uint importRva)
        {
            int desc = (int)importRva;
            while (desc + 20 <= mapped.Length)
            {
                uint oft = BitConverter.ToUInt32(mapped, desc);
                uint nameRva = BitConverter.ToUInt32(mapped, desc + 12);
                uint ft = BitConverter.ToUInt32(mapped, desc + 16);
                if (oft == 0 && nameRva == 0 && ft == 0) break;
                string dllName = ReadCString(mapped, (int)nameRva);
                IntPtr remoteMod = RemoteLoadLibrary(hProcess, hThread, scratch, loadLibraryAddr, dllName);
                if (remoteMod == IntPtr.Zero) throw new Exception("目标进程加载依赖失败: " + dllName);

                IntPtr localMod = GetModuleHandleW(dllName);
                if (localMod == IntPtr.Zero)
                {
                    localMod = LoadLibraryW(dllName);
                    if (localMod == IntPtr.Zero) throw new Exception("本机加载依赖失败: " + dllName);
                }
                if (localMod != remoteMod)
                {
                    throw new Exception("依赖模块基址不一致: " + dllName);
                }

                uint thunkRva = oft != 0 ? oft : ft;
                int idx = 0;
                while (true)
                {
                    int thunkOff = (int)(thunkRva + (uint)(idx * 8));
                    if (thunkOff + 8 > mapped.Length) throw new Exception("导入表越界");
                    ulong val = BitConverter.ToUInt64(mapped, thunkOff);
                    if (val == 0) break;
                    IntPtr proc;
                    if ((val & 0x8000000000000000UL) != 0)
                    {
                        proc = GetProcAddressOrdinal(localMod, new IntPtr((int)(val & 0xFFFF)));
                    }
                    else
                    {
                        int hintName = (int)(val & 0x7FFFFFFFUL);
                        string fn = ReadCString(mapped, hintName + 2);
                        proc = GetProcAddress(localMod, fn);
                    }
                    if (proc == IntPtr.Zero) throw new Exception("解析导入函数失败: " + dllName);
                    int dest = (int)(ft + (uint)(idx * 8));
                    byte[] ab = BitConverter.GetBytes(proc.ToInt64());
                    Buffer.BlockCopy(ab, 0, mapped, dest, 8);
                    idx++;
                }
                desc += 20;
            }
        }

        static string ReadCString(byte[] buf, int off)
        {
            int end = off;
            while (end < buf.Length && buf[end] != 0) end++;
            return Encoding.ASCII.GetString(buf, off, end - off);
        }

        static IntPtr RemoteLoadLibrary(IntPtr hProcess, IntPtr hThread, IntPtr scratch, IntPtr loadLibraryAddr, string dllName)
        {
            IntPtr strAddr = Add(scratch, 0x800);
            byte[] nb = Encoding.Unicode.GetBytes(dllName + "\0");
            WriteBytes(hProcess, strAddr, nb);
            StubBuilder sb = new StubBuilder();
            sb.SubRsp(0x28);
            sb.MovRcxImm(strAddr.ToInt64());
            sb.MovRaxImm(loadLibraryAddr.ToInt64());
            sb.CallRax();
            sb.AddRsp(0x28);
            sb.StoreResult(Add(scratch, 0x400).ToInt64(), Add(scratch, 0x408).ToInt64());
            return RemoteCall(hProcess, hThread, scratch, sb.ToArray());
        }

        static IntPtr CallRtlAddFunctionTable(IntPtr hProcess, IntPtr hThread, IntPtr scratch, IntPtr funcAddr, IntPtr tableAddr, int entryCount, long baseAddr)
        {
            StubBuilder sb = new StubBuilder();
            sb.SubRsp(0x28);
            sb.MovRcxImm(tableAddr.ToInt64());
            sb.MovRdxImm(entryCount);
            sb.MovR8Imm(baseAddr);
            sb.MovRaxImm(funcAddr.ToInt64());
            sb.CallRax();
            sb.AddRsp(0x28);
            sb.StoreResult(Add(scratch, 0x400).ToInt64(), Add(scratch, 0x408).ToInt64());
            return RemoteCall(hProcess, hThread, scratch, sb.ToArray());
        }

        static IntPtr CallDllMain(IntPtr hProcess, IntPtr hThread, IntPtr scratch, IntPtr moduleBase, IntPtr entryAddr)
        {
            StubBuilder sb = new StubBuilder();
            sb.SubRsp(0x28);
            sb.MovRcxImm(moduleBase.ToInt64());
            sb.MovRdxImm(1);
            sb.Emit(new byte[] { 0x45, 0x31, 0xC0 });
            sb.MovRaxImm(entryAddr.ToInt64());
            sb.CallRax();
            sb.AddRsp(0x28);
            sb.StoreResult(Add(scratch, 0x400).ToInt64(), Add(scratch, 0x408).ToInt64());
            return RemoteCall(hProcess, hThread, scratch, sb.ToArray());
        }

        static IntPtr CallSetInstanceOffset(IntPtr hProcess, IntPtr hThread, IntPtr scratch, IntPtr funcAddr,
            int index, long mutexAddr, long globalAddr, long hostAddr, long hookAddr)
        {
            StubBuilder sb = new StubBuilder();
            sb.SubRsp(0x28);
            sb.MovRcxImm(index);
            sb.MovRdxImm(mutexAddr);
            sb.MovR8Imm(globalAddr);
            sb.MovR9Imm(hostAddr);
            sb.MovRaxImm(hookAddr);
            sb.Emit(new byte[] { 0x48, 0x89, 0x44, 0x24, 0x20 });
            sb.MovRaxImm(funcAddr.ToInt64());
            sb.CallRax();
            sb.AddRsp(0x28);
            sb.StoreResult(Add(scratch, 0x400).ToInt64(), Add(scratch, 0x408).ToInt64());
            return RemoteCall(hProcess, hThread, scratch, sb.ToArray());
        }

        static IntPtr RemoteCall(IntPtr hProcess, IntPtr hThread, IntPtr scratch, byte[] stub)
        {
            IntPtr resultPtr = Add(scratch, 0x400);
            IntPtr donePtr = Add(scratch, 0x408);
            IntPtr ctxMem = VirtualAlloc(IntPtr.Zero, new IntPtr(0x1000), MEM_COMMIT | MEM_RESERVE, 0x04);
            if (ctxMem == IntPtr.Zero) throw new Exception("分配线程上下文内存失败");
            try
            {
                WriteBytes(hProcess, resultPtr, new byte[8]);
                WriteBytes(hProcess, donePtr, new byte[8]);
                WriteBytes(hProcess, scratch, stub);

                Marshal.WriteInt32(ctxMem, 0x30, 0x0010000B);
                if (!GetThreadContext(hThread, ctxMem))
                    throw new Exception("读取线程上下文失败，错误码 " + Marshal.GetLastWin32Error());
                long origRsp = Marshal.ReadInt64(ctxMem, 0x98);
                long origRip = Marshal.ReadInt64(ctxMem, 0xF8);
                Dbg("RC getctx ok rsp=0x" + origRsp.ToString("X") + " rip=0x" + origRip.ToString("X") + " scratch=0x" + scratch.ToInt64().ToString("X"));
                byte[] backup = new byte[0x4D0];
                Marshal.Copy(ctxMem, backup, 0, backup.Length);

                Marshal.WriteInt64(ctxMem, 0x98, origRsp - 0x800);
                Marshal.WriteInt64(ctxMem, 0xF8, scratch.ToInt64());
                if (!SetThreadContext(hThread, ctxMem))
                    throw new Exception("设置线程上下文失败，错误码 " + Marshal.GetLastWin32Error());
                Dbg("RC setctx ok, resuming");
                if (ResumeThread(hThread) == 0xFFFFFFFF)
                    throw new Exception("恢复线程执行失败，错误码 " + Marshal.GetLastWin32Error());
                Dbg("RC resumed stub");

                Stopwatch sw = Stopwatch.StartNew();
                bool done = false;
                while (sw.ElapsedMilliseconds < 20000)
                {
                    byte[] f = ReadBytes(hProcess, donePtr, 8);
                    if (BitConverter.ToInt64(f, 0) != 0) { done = true; break; }
                    System.Threading.Thread.Sleep(1);
                }
                Dbg("RC done=" + done);
                if (!done) throw new Exception("注入线程执行超时");
                byte[] rb = ReadBytes(hProcess, resultPtr, 8);
                Dbg("RC result=0x" + BitConverter.ToInt64(rb, 0).ToString("X"));
                IntPtr result = new IntPtr(BitConverter.ToInt64(rb, 0));

                if (SuspendThread(hThread) == 0xFFFFFFFF)
                    throw new Exception("挂起线程失败，错误码 " + Marshal.GetLastWin32Error());
                Dbg("RC suspend returned");
                Marshal.Copy(backup, 0, ctxMem, backup.Length);
                if (!SetThreadContext(hThread, ctxMem))
                    throw new Exception("恢复线程上下文失败，错误码 " + Marshal.GetLastWin32Error());
                Dbg("RC restored ctx");
                return result;
            }
            finally
            {
                VirtualFree(ctxMem, IntPtr.Zero, MEM_RELEASE);
            }
        }

        static IntPtr Add(IntPtr p, long offset)
        {
            return new IntPtr(p.ToInt64() + offset);
        }

        static void WriteBytes(IntPtr hProcess, IntPtr addr, byte[] data)
        {
            int done = 0;
            while (done < data.Length)
            {
                int chunk = data.Length - done;
                byte[] tmp = new byte[chunk];
                Buffer.BlockCopy(data, done, tmp, 0, chunk);
                IntPtr written;
                if (!WriteProcessMemory(hProcess, Add(addr, done), tmp, new IntPtr(chunk), out written))
                {
                    throw new Exception("写远程内存失败，错误码 " + Marshal.GetLastWin32Error());
                }
                int n = (int)written;
                if (n <= 0) throw new Exception("写远程内存未完成");
                done += n;
            }
        }

        static byte[] ReadBytes(IntPtr hProcess, IntPtr addr, int length)
        {
            byte[] buf = new byte[length];
            int done = 0;
            while (done < length)
            {
                int chunk = length - done;
                byte[] tmp = new byte[chunk];
                IntPtr read;
                if (!ReadProcessMemory(hProcess, Add(addr, done), tmp, new IntPtr(chunk), out read))
                {
                    throw new Exception("读远程内存失败，错误码 " + Marshal.GetLastWin32Error());
                }
                int n = (int)read;
                if (n <= 0) throw new Exception("读远程内存未完成");
                Buffer.BlockCopy(tmp, 0, buf, done, n);
                done += n;
            }
            return buf;
        }

        sealed class StubBuilder
        {
            readonly System.Collections.Generic.List<byte> data = new System.Collections.Generic.List<byte>();

            public void Emit(byte[] b)
            {
                data.AddRange(b);
            }

            public void SubRsp(int n)
            {
                if (n == 0x28) Emit(new byte[] { 0x48, 0x83, 0xEC, 0x28 });
                else throw new NotSupportedException();
            }

            public void AddRsp(int n)
            {
                if (n == 0x28) Emit(new byte[] { 0x48, 0x83, 0xC4, 0x28 });
                else throw new NotSupportedException();
            }

            public void MovRcxImm(long v)
            {
                data.Add(0x48); data.Add(0xB9); AddU64(v);
            }

            public void MovRdxImm(long v)
            {
                data.Add(0x48); data.Add(0xBA); AddU64(v);
            }

            public void MovR8Imm(long v)
            {
                data.Add(0x49); data.Add(0xB8); AddU64(v);
            }

            public void MovR9Imm(long v)
            {
                data.Add(0x49); data.Add(0xB9); AddU64(v);
            }

            public void MovRaxImm(long v)
            {
                data.Add(0x48); data.Add(0xB8); AddU64(v);
            }

            public void CallRax()
            {
                data.Add(0xFF); data.Add(0xD0);
            }

            public void StoreResult(long resultPtr, long donePtr)
            {
                MovRcxImm(resultPtr);
                Emit(new byte[] { 0x48, 0x89, 0x01 });
                MovRcxImm(donePtr);
                Emit(new byte[] { 0x48, 0xC7, 0x01, 0x01, 0x00, 0x00, 0x00 });
                Emit(new byte[] { 0xEB, 0xFE });
            }

            void AddU64(long v)
            {
                data.AddRange(BitConverter.GetBytes(v));
            }

            public byte[] ToArray()
            {
                return data.ToArray();
            }
        }
    }
}