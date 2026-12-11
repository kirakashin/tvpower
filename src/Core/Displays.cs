using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TvPower.Core
{
    /// <summary>A display in the active layout, as Windows identifies it from its EDID.</summary>
    public sealed class Display
    {
        public bool Readable;   // false: Windows could not tell what it is this time
        public string Name = "";
        public ushort Manufacturer, Product;
        public string Connection = "";

        public bool IsTv(Config cfg) => Readable && Manufacturer == cfg.EdidManufacturer && Product == cfg.EdidProduct;

        /// <summary>The three-letter PNP vendor code (HRE, SNY, SAM, ...) packed into the manufacturer id.</summary>
        public string Vendor
        {
            get
            {
                int v = ((Manufacturer & 0xFF) << 8) | (Manufacturer >> 8);   // Windows hands over the EDID bytes swapped
                var letters = new char[3];
                for (int i = 0; i < 3; i++)
                {
                    int x = (v >> (10 - 5 * i)) & 0x1F;
                    if (x < 1 || x > 26) return "?";
                    letters[i] = (char)('A' + x - 1);
                }
                return new string(letters);
            }
        }
    }

    /// <summary>The active Windows display layout. Windows CCD API (QueryDisplayConfig).</summary>
    public static class Displays
    {
        const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
        const uint EDID_IDS_VALID = 0x4;   // DISPLAYCONFIG_TARGET_DEVICE_NAME_FLAGS.edidIdsValid (third bit)
        const int ERROR_SUCCESS = 0;

        /// <summary>True or false, or null when Windows could not answer this time (the layout is changing).</summary>
        public static bool? TvInLayout(Config cfg)
        {
            List<Display> monitors = Active();
            if (monitors == null || monitors.Count == 0) return null;   // none at all: mid-switch or locked, not "the TV left"
            if (monitors.Exists(m => m.IsTv(cfg))) return true;
            // A display whose identity could not be read might be the TV: do not report it as gone.
            return monitors.Exists(m => !m.Readable) ? (bool?)null : false;
        }

        /// <summary>The displays in the active layout, or null when Windows could not answer this time.</summary>
        public static List<Display> Active()
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint nPaths, out uint nModes) != ERROR_SUCCESS)
                return null;
            var paths = new DISPLAYCONFIG_PATH_INFO[nPaths];
            var modes = new DISPLAYCONFIG_MODE_INFO[nModes];
            // ERROR_INSUFFICIENT_BUFFER here means the layout changed between the two calls: try again later.
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref nPaths, paths, ref nModes, modes, IntPtr.Zero) != ERROR_SUCCESS)
                return null;
            var result = new List<Display>();
            for (int i = 0; i < nPaths; i++)
            {
                var name = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                name.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                name.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_TARGET_DEVICE_NAME));
                name.header.adapterId = paths[i].targetInfo.adapterId;
                name.header.id = paths[i].targetInfo.id;
                // Without valid EDID ids (just woken, HDMI handshake not done) this might be the TV: unknown, not "not the TV".
                if (DisplayConfigGetDeviceInfo(ref name) != ERROR_SUCCESS || (name.flags & EDID_IDS_VALID) == 0)
                {
                    result.Add(new Display());
                    continue;
                }
                result.Add(new Display
                {
                    Readable = true,
                    Name = name.monitorFriendlyDeviceName ?? "",
                    Manufacturer = name.edidManufactureId,
                    Product = name.edidProductCodeId,
                    Connection = ConnectionName(paths[i].targetInfo.outputTechnology),
                });
            }
            return result;
        }

        static string ConnectionName(uint tech)
        {
            switch (tech)
            {
                case 0: return "VGA";
                case 4: return "DVI";
                case 5: return "HDMI";
                case 10: return "DisplayPort";
                case 6: case 11: case 0x80000000: return "built-in";
                case 15: return "Miracast";
                case 16: return "USB/indirect";
                default: return "other";
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_RATIONAL { public uint Numerator, Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_SOURCE_INFO { public LUID adapterId; public uint id, modeInfoIdx, statusFlags; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id, modeInfoIdx, outputTechnology, rotation, scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        // 64 bytes: the 48-byte union after the header is not read here.
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        struct DISPLAYCONFIG_MODE_INFO { public uint infoType, id; public LUID adapterId; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_DEVICE_INFO_HEADER { public uint type, size; public LUID adapterId; public uint id; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint flags, outputTechnology;
            public ushort edidManufactureId, edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
        }

        [DllImport("user32.dll")]
        static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
                                             ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
                                             IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);
    }
}
