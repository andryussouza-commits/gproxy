using System;
using System.Runtime.InteropServices;

namespace GProxy.Interop
{
    internal static class IpHelper
    {
        private const int AfInet = 2;
        private const int AfInet6 = 23;
        private const int TcpTableOwnerPidAll = 5;
        private const int UdpTableOwnerPid = 1;
        private const uint MibTcpStateDeleteTcb = 12;

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcpRow
        {
            public uint dwState;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcpRowOwnerPid
        {
            public uint dwState;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
            public uint dwOwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcp6RowOwnerPid
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucLocalAddr;
            public uint dwLocalScopeId;
            public uint dwLocalPort;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucRemoteAddr;
            public uint dwRemoteScopeId;
            public uint dwRemotePort;
            public uint dwState;
            public uint dwOwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibUdpRowOwnerPid
        {
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwOwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibUdp6RowOwnerPid
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucLocalAddr;
            public uint dwLocalScopeId;
            public uint dwLocalPort;
            public uint dwOwningPid;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, [MarshalAs(UnmanagedType.Bool)] bool sort, int ipVersion, int tblClass, uint reserved);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int dwOutBufLen, [MarshalAs(UnmanagedType.Bool)] bool sort, int ipVersion, int tblClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetTcpEntry(ref MibTcpRow pTcpRow);

        private static ushort PortaDeRede(uint dwPort)
        {
            ushort raw = unchecked((ushort)dwPort);
            return (ushort)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));
        }

        private static uint IpDeRede(uint dwAddr)
        {
            uint b0 = dwAddr & 0xFF;
            uint b1 = (dwAddr >> 8) & 0xFF;
            uint b2 = (dwAddr >> 16) & 0xFF;
            uint b3 = (dwAddr >> 24) & 0xFF;
            return (b0 << 24) | (b1 << 16) | (b2 << 8) | b3;
        }

        public static bool TentarObterPidTcp4(uint ipLocal, ushort portaLocal, uint ipRemoto, ushort portaRemota, out uint pid)
        {
            pid = 0;
            int tamanho = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref tamanho, false, AfInet, TcpTableOwnerPidAll, 0);
            if (tamanho <= 0) return false;

            IntPtr buf = Marshal.AllocHGlobal(tamanho);
            try
            {
                if (GetExtendedTcpTable(buf, ref tamanho, false, AfInet, TcpTableOwnerPidAll, 0) != 0)
                    return false;

                int qtd = Marshal.ReadInt32(buf);
                IntPtr ptr = IntPtr.Add(buf, 4);
                int tamRow = Marshal.SizeOf(typeof(MibTcpRowOwnerPid));
                uint fallbackPid = 0;

                for (int i = 0; i < qtd; i++)
                {
                    var row = (MibTcpRowOwnerPid)Marshal.PtrToStructure(ptr, typeof(MibTcpRowOwnerPid));
                    ptr = IntPtr.Add(ptr, tamRow);

                    if (PortaDeRede(row.dwLocalPort) != portaLocal) continue;

                    uint rIpLocal = IpDeRede(row.dwLocalAddr);
                    uint rIpRemoto = IpDeRede(row.dwRemoteAddr);
                    ushort rPortaRemota = PortaDeRede(row.dwRemotePort);

                    if (rIpLocal == ipLocal && rIpRemoto == ipRemoto && rPortaRemota == portaRemota)
                    {
                        pid = row.dwOwningPid;
                        return pid != 0;
                    }
                    if (fallbackPid == 0 && (rIpLocal == ipLocal || rIpLocal == 0))
                        fallbackPid = row.dwOwningPid;
                }

                if (fallbackPid != 0)
                {
                    pid = fallbackPid;
                    return true;
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        public static bool TentarObterPidUdp4(uint ipLocal, ushort portaLocal, out uint pid)
        {
            pid = 0;
            int tamanho = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref tamanho, false, AfInet, UdpTableOwnerPid, 0);
            if (tamanho <= 0) return false;

            IntPtr buf = Marshal.AllocHGlobal(tamanho);
            try
            {
                if (GetExtendedUdpTable(buf, ref tamanho, false, AfInet, UdpTableOwnerPid, 0) != 0)
                    return false;

                int qtd = Marshal.ReadInt32(buf);
                IntPtr ptr = IntPtr.Add(buf, 4);
                int tamRow = Marshal.SizeOf(typeof(MibUdpRowOwnerPid));
                uint fallbackPid = 0;

                for (int i = 0; i < qtd; i++)
                {
                    var row = (MibUdpRowOwnerPid)Marshal.PtrToStructure(ptr, typeof(MibUdpRowOwnerPid));
                    ptr = IntPtr.Add(ptr, tamRow);

                    if (PortaDeRede(row.dwLocalPort) != portaLocal) continue;
                    uint rIpLocal = IpDeRede(row.dwLocalAddr);
                    if (rIpLocal == ipLocal)
                    {
                        pid = row.dwOwningPid;
                        return pid != 0;
                    }
                    if (fallbackPid == 0 && rIpLocal == 0)
                        fallbackPid = row.dwOwningPid;
                }

                if (fallbackPid != 0)
                {
                    pid = fallbackPid;
                    return true;
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        public static bool TentarObterPidTcp6(ushort portaLocal, out uint pid)
        {
            pid = 0;
            int tamanho = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref tamanho, false, AfInet6, TcpTableOwnerPidAll, 0);
            if (tamanho <= 0) return false;

            IntPtr buf = Marshal.AllocHGlobal(tamanho);
            try
            {
                if (GetExtendedTcpTable(buf, ref tamanho, false, AfInet6, TcpTableOwnerPidAll, 0) != 0)
                    return false;

                int qtd = Marshal.ReadInt32(buf);
                IntPtr ptr = IntPtr.Add(buf, 4);
                int tamRow = Marshal.SizeOf(typeof(MibTcp6RowOwnerPid));

                for (int i = 0; i < qtd; i++)
                {
                    var row = (MibTcp6RowOwnerPid)Marshal.PtrToStructure(ptr, typeof(MibTcp6RowOwnerPid));
                    ptr = IntPtr.Add(ptr, tamRow);

                    if (PortaDeRede(row.dwLocalPort) == portaLocal && row.dwOwningPid != 0)
                    {
                        pid = row.dwOwningPid;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        public static bool TentarObterPidUdp6(ushort portaLocal, out uint pid)
        {
            pid = 0;
            int tamanho = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref tamanho, false, AfInet6, UdpTableOwnerPid, 0);
            if (tamanho <= 0) return false;

            IntPtr buf = Marshal.AllocHGlobal(tamanho);
            try
            {
                if (GetExtendedUdpTable(buf, ref tamanho, false, AfInet6, UdpTableOwnerPid, 0) != 0)
                    return false;

                int qtd = Marshal.ReadInt32(buf);
                IntPtr ptr = IntPtr.Add(buf, 4);
                int tamRow = Marshal.SizeOf(typeof(MibUdp6RowOwnerPid));

                for (int i = 0; i < qtd; i++)
                {
                    var row = (MibUdp6RowOwnerPid)Marshal.PtrToStructure(ptr, typeof(MibUdp6RowOwnerPid));
                    ptr = IntPtr.Add(ptr, tamRow);

                    if (PortaDeRede(row.dwLocalPort) == portaLocal && row.dwOwningPid != 0)
                    {
                        pid = row.dwOwningPid;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        public static int FecharConexoesTcp4Diretas(uint pid, Func<uint, bool> ehIpLocal)
        {
            int fechadas = 0;
            int tamanho = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref tamanho, false, AfInet, TcpTableOwnerPidAll, 0);
            if (tamanho <= 0) return 0;

            IntPtr buf = Marshal.AllocHGlobal(tamanho);
            try
            {
                if (GetExtendedTcpTable(buf, ref tamanho, false, AfInet, TcpTableOwnerPidAll, 0) != 0)
                    return 0;

                int qtd = Marshal.ReadInt32(buf);
                IntPtr ptr = IntPtr.Add(buf, 4);
                int tamRow = Marshal.SizeOf(typeof(MibTcpRowOwnerPid));

                for (int i = 0; i < qtd; i++)
                {
                    var row = (MibTcpRowOwnerPid)Marshal.PtrToStructure(ptr, typeof(MibTcpRowOwnerPid));
                    ptr = IntPtr.Add(ptr, tamRow);

                    if (row.dwOwningPid != pid) continue;
                    // Ignora LISTEN (2) e conexões já em fechamento
                    if (row.dwState == 2 || row.dwState == 12) continue;

                    uint ipRemoto = IpDeRede(row.dwRemoteAddr);
                    if (ipRemoto == 0 || (ehIpLocal != null && ehIpLocal(ipRemoto))) continue;

                    var matar = new MibTcpRow
                    {
                        dwState = MibTcpStateDeleteTcb,
                        dwLocalAddr = row.dwLocalAddr,
                        dwLocalPort = row.dwLocalPort,
                        dwRemoteAddr = row.dwRemoteAddr,
                        dwRemotePort = row.dwRemotePort
                    };
                    if (SetTcpEntry(ref matar) == 0)
                        fechadas++;
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            return fechadas;
        }
    }
}
