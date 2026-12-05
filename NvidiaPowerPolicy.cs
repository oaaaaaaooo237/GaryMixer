using System;
using System.Runtime.InteropServices;

// NVML can lose its power-range fields on Windows resume. Read the driver's
// live NVAPI policy for the exact PCI device when that happens.
internal static class NvidiaPowerPolicy
{
    private const uint ReferencePower = 100000;
    private const int PolicyInfoWords = 46, PolicyStatusWords = 18;
    private const int PolicyTarget = 4;
    private const uint NvapiInitialize = 0x0150E828, NvapiUnload = 0xD22BDD7E;
    private const uint EnumerateGpus = 0xE5AC921F, ReadBusId = 0x1BE0B8E5, ReadSlotId = 0x2A0A350F;
    private const uint ReadPolicyInfo = 0x34206D86, ReadPolicyStatus = 0x70916171;

    internal sealed class Range
    {
        internal readonly decimal Current, Minimum, Default, Maximum;
        internal Range(decimal current, decimal minimum, decimal defaultLimit, decimal maximum)
        {
            Current = current;
            Minimum = minimum;
            Default = defaultLimit;
            Maximum = maximum;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct PciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] internal string LegacyBusId;
        internal uint Domain, Bus, Device, DeviceId, SubsystemId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string BusId;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Enumerate([Out] IntPtr[] handles, out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadNumber(IntPtr handle, out uint number);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadPolicy(IntPtr handle, [In, Out] uint[] words);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvapi64.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nvapi_QueryInterface(uint id);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CharSet = CharSet.Ansi)]
    private static extern int nvmlDeviceGetHandleByUUID(string uuid, out IntPtr device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, out PciInfo pci);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementLimit(IntPtr device, out uint milliwatts);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(
        IntPtr device, out uint minimum, out uint maximum);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint milliwatts);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")] private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint milliwatts);

    private static T GetFunction<T>(uint id) where T : class
    {
        var address = nvapi_QueryInterface(id);
        return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(address, typeof(T)) as T;
    }

    private static IntPtr FindPhysicalGpu(PciInfo pci)
    {
        // NVAPI supplies bus and slot only. An ambiguous or non-zero-domain
        // mapping must not enable a power control for another card.
        if (pci.Domain != 0 || pci.BusId == null || !pci.BusId.EndsWith(".0", StringComparison.Ordinal))
            return IntPtr.Zero;

        var enumerate = GetFunction<Enumerate>(EnumerateGpus);
        var readBus = GetFunction<ReadNumber>(ReadBusId);
        var readSlot = GetFunction<ReadNumber>(ReadSlotId);
        if (enumerate == null || readBus == null || readSlot == null) return IntPtr.Zero;
        var handles = new IntPtr[64];
        uint count;
        if (enumerate(handles, out count) != 0 || count > handles.Length) return IntPtr.Zero;

        var match = IntPtr.Zero;
        for (int i = 0; i < count; ++i)
        {
            uint bus, slot;
            if (readBus(handles[i], out bus) != 0 || readSlot(handles[i], out slot) != 0)
                return IntPtr.Zero;
            if (bus != pci.Bus || slot != pci.Device) continue;
            if (match != IntPtr.Zero) return IntPtr.Zero;
            match = handles[i];
        }
        return match;
    }

    private static uint[] PolicyBuffer(int words)
    {
        var buffer = new uint[words];
        buffer[0] = (1u << 16) | (uint)(words * sizeof(uint));
        return buffer;
    }

    internal static Range Read(string uuid)
    {
        Range range = null;
        WithGpu(uuid, gpu =>
        {
            range = ReadNvml(gpu) ?? ReadNvapi(gpu);
            return 0;
        });
        return range;
    }

    internal static int Apply(string uuid, int? watts)
    {
        return WithGpu(uuid, gpu =>
        {
            var range = ReadNvml(gpu) ?? ReadNvapi(gpu);
            if (range == null) return 3;
            var requested = watts ?? range.Default;
            if (requested < range.Minimum || requested > range.Maximum) return 4;
            var target = (uint)(requested * 1000);

            // The native NVML setter can still work when the power-range
            // query fails. nvidia-smi rejects the operation in that state.
            if (nvmlDeviceSetPowerManagementLimit(gpu, target) != 0) return 5;
            uint actual;
            return nvmlDeviceGetPowerManagementLimit(gpu, out actual) == 0 && actual == target ? 0 : 6;
        });
    }

    private static int WithGpu(string uuid, Func<IntPtr, int> action)
    {
        try
        {
            if (nvmlInit_v2() != 0) return 3;
            try
            {
                IntPtr gpu;
                return nvmlDeviceGetHandleByUUID(uuid, out gpu) == 0 ? action(gpu) : 3;
            }
            finally { nvmlShutdown(); }
        }
        catch (DllNotFoundException) { return 3; }
        catch (EntryPointNotFoundException) { return 3; }
    }

    private static Range ReadNvml(IntPtr gpu)
    {
        uint current, minimum, defaultLimit, maximum;
        if (nvmlDeviceGetPowerManagementLimit(gpu, out current) != 0 ||
            nvmlDeviceGetPowerManagementLimitConstraints(gpu, out minimum, out maximum) != 0 ||
            nvmlDeviceGetPowerManagementDefaultLimit(gpu, out defaultLimit) != 0 ||
            minimum == 0 || minimum >= maximum || defaultLimit < minimum || defaultLimit > maximum ||
            current < minimum || current > maximum)
            return null;
        return new Range(current / 1000m, minimum / 1000m, defaultLimit / 1000m, maximum / 1000m);
    }

    private static Range ReadNvapi(IntPtr nvmlGpu)
    {
        PciInfo pci;
        uint currentMilliwatts;
        if (nvmlDeviceGetPciInfo_v3(nvmlGpu, out pci) != 0 ||
            nvmlDeviceGetPowerManagementLimit(nvmlGpu, out currentMilliwatts) != 0 ||
            currentMilliwatts == 0)
            return null;

        var initialize = GetFunction<Initialize>(NvapiInitialize);
        var unload = GetFunction<Initialize>(NvapiUnload);
        if (initialize == null || unload == null || initialize() != 0) return null;
        try
        {
            var gpu = FindPhysicalGpu(pci);
            var getInfo = GetFunction<ReadPolicy>(ReadPolicyInfo);
            var getStatus = GetFunction<ReadPolicy>(ReadPolicyStatus);
            if (gpu == IntPtr.Zero || getInfo == null || getStatus == null) return null;
            var info = PolicyBuffer(PolicyInfoWords);
            var status = PolicyBuffer(PolicyStatusWords);
            if (getInfo(gpu, info) != 0 || getStatus(gpu, status) != 0) return null;

            // V1 power policies use thousandths of one percent. Only a
            // single performance-state policy can be converted unambiguously.
            if (info[1] != 0x0101 || status[1] != 1 || info[2] != status[2]) return null;
            uint minimum = info[5], defaultLimit = info[8], maximum = info[11], current = status[PolicyTarget];
            if (minimum == 0 || minimum >= maximum || defaultLimit < minimum ||
                defaultLimit > maximum || current < minimum || current > maximum)
                return null;

            // Two integer APIs express this setting at different resolutions.
            // Stabilize the reference to 1 W and verify both readings agree
            // within half the vendor policy's step plus NVML's rounding.
            decimal currentWatts = currentMilliwatts / 1000m;
            decimal referenceWatts = Math.Round(currentWatts * ReferencePower / current);
            decimal wattsPerUnit = referenceWatts / ReferencePower;
            if (Math.Abs(currentWatts - current * wattsPerUnit) > (wattsPerUnit + 0.001m) / 2)
                return null;

            return new Range(currentWatts, minimum * wattsPerUnit, defaultLimit * wattsPerUnit,
                maximum * wattsPerUnit);
        }
        finally { unload(); }
    }
}
