using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FaceOrbit;

/// <summary>Just enough of Windows Portable Devices to read a phone fast: a folder's details are asked for in one
/// request and every file is opened by its object id (no searching by path). The phone is opened for reading only.</summary>
public sealed class Wpd : IDisposable
{
    public sealed class Item
    {
        public string Id, Name;
        public bool Folder;
        public long Size;
        public DateTime? Taken;
    }

    public const string Root = "DEVICE";
    const uint GenericRead = 0x80000000;

    readonly IPortableDevice device;
    readonly IPortableDeviceContent content;
    readonly IPortableDeviceProperties properties;
    readonly IPortableDevicePropertiesBulk bulk;      // null when the phone's driver cannot answer in bulk
    readonly IPortableDeviceResources resources;
    readonly IPortableDeviceKeyCollection keys;
    byte[] buffer = Array.Empty<byte>();
    public bool Bulk => bulk != null && !bulkBroken;
    bool bulkBroken;

    static T Create<T>(string clsid) => (T)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(clsid)));
    static IPortableDeviceValues NewValues() => Create<IPortableDeviceValues>("0c15d503-d017-47ce-9016-7b3f978721cc");
    static IPortableDeviceManager Manager() => Create<IPortableDeviceManager>("0af10cec-2ecd-4b92-9581-34f6ae0637f3");

    /// <summary>Connected phones and cameras: (device id, name shown).</summary>
    public static List<(string Id, string Name)> Devices()
    {
        var m = Manager();
        m.RefreshDeviceList();
        uint count = 0;
        m.GetDevices(null, ref count);
        var list = new List<(string, string)>();
        if (count == 0) return list;
        var ptrs = new IntPtr[count];
        m.GetDevices(ptrs, ref count);
        for (int i = 0; i < count; i++)
        {
            var id = Marshal.PtrToStringUni(ptrs[i]);
            Marshal.FreeCoTaskMem(ptrs[i]);
            var name = Text(m, id, false);
            if (name == "") name = Text(m, id, true);
            // memory cards and pen drives also appear in this list; they are not phones
            if (!id.Contains("WPDBUSENUM", StringComparison.OrdinalIgnoreCase)) list.Add((id, name == "" ? "Phone" : name));
        }
        return list;
    }

    static string Text(IPortableDeviceManager m, string id, bool description)
    {
        uint n = 512;
        var chars = Marshal.AllocCoTaskMem((int)n * 2);
        try
        {
            Marshal.WriteInt16(chars, 0);
            if (description) m.GetDeviceDescription(id, chars, ref n); else m.GetDeviceFriendlyName(id, chars, ref n);
            return Marshal.PtrToStringUni(chars);
        }
        catch (Exception e) when (e is COMException or NullReferenceException or ArgumentException) { return ""; }
        finally { Marshal.FreeCoTaskMem(chars); }
    }

    public Wpd(string deviceId)
    {
        var client = NewValues();
        var info = new Guid("204D9F0C-2292-4080-9F42-40664E70F859");
        client.SetStringValue(new Key(info, 2), "Face Orbit");
        client.SetUnsignedIntegerValue(new Key(info, 3), 2);
        client.SetUnsignedIntegerValue(new Key(info, 4), 0);
        client.SetUnsignedIntegerValue(new Key(info, 9), GenericRead);
        device = Create<IPortableDevice>("f7c0039a-4762-488a-b4b3-760ef9a1ba9b");
        device.Open(deviceId, client);
        device.Content(out content);
        content.Properties(out properties);
        content.Transfer(out resources);
        bulk = properties as IPortableDevicePropertiesBulk;
        keys = Create<IPortableDeviceKeyCollection>("de2d022d-2480-43be-97f0-d1fa2cf98f4f");
        foreach (var pid in new uint[] { PidName, PidType, PidHidden, PidSize, PidFileName, PidCreated, PidModified, PidAuthored, PidId })
            keys.Add(Obj(pid));
    }

    public void Dispose()
    {
        try { device.Close(); } catch (COMException) { }
    }

    const uint PidId = 2, PidName = 4, PidType = 7, PidHidden = 9, PidSize = 11, PidFileName = 12, PidCreated = 18, PidModified = 19, PidAuthored = 20;
    static Key Obj(uint pid) => new(new Guid("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C"), pid);
    static readonly Guid FolderType = new("27E2E392-A111-48E0-AB0C-E17705A05F85"), StorageType = new("99ED0160-17FF-4C44-9D98-1D7A6F941921");

    public List<string> ChildIds(string parent, CancellationToken stop = default)
    {
        content.EnumObjects(0, parent, IntPtr.Zero, out var list);
        var ids = new List<string>();
        var ptrs = new IntPtr[256];
        while (!stop.IsCancellationRequested)
        {
            uint got = 0;
            int hr = list.Next((uint)ptrs.Length, ptrs, ref got);
            for (int i = 0; i < got; i++) { ids.Add(Marshal.PtrToStringUni(ptrs[i])); Marshal.FreeCoTaskMem(ptrs[i]); }
            if (hr != 0 || got == 0) break;
        }
        Marshal.ReleaseComObject(list);
        return ids;
    }

    /// <summary>Name, size, type and date of many objects, a few hundred per request.</summary>
    public IEnumerable<Item> Describe(List<string> ids, CancellationToken stop = default)
    {
        const int Batch = 200;
        for (int at = 0; at < ids.Count && !stop.IsCancellationRequested; at += Batch)
        {
            var slice = ids.GetRange(at, Math.Min(Batch, ids.Count - at));
            Dictionary<string, Item> got = null;
            if (Bulk)
                try { got = DescribeTogether(slice, stop); }
                catch (Exception e) when (e is COMException or InvalidCastException or NotImplementedException or TimeoutException) { bulkBroken = true; }
            foreach (var id in slice)
            {
                if (stop.IsCancellationRequested) yield break;
                if (got != null && got.TryGetValue(id, out var item)) yield return item;
                else
                {
                    Item one = null;
                    try { properties.GetValues(id, keys, out var v); one = Read(v, id); Marshal.ReleaseComObject(v); }
                    catch (COMException) { /* an object the phone will not describe is left out */ }
                    if (one != null) yield return one;
                }
            }
        }
    }

    Dictionary<string, Item> DescribeTogether(List<string> ids, CancellationToken stop)
    {
        var wanted = Create<IPortableDevicePropVariantCollection>("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9");
        foreach (var id in ids)
        {
            var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(id) };
            try { wanted.Add(ref value); }
            finally { PropVariantClear(ref value); }
        }
        var answer = new Collector();
        bulk.QueueGetValuesByObjectList(wanted, keys, answer, out var context);
        bulk.Start(ref context);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!answer.Done.Wait(100))
            if (stop.IsCancellationRequested || waited.Elapsed.TotalSeconds > 120)
            {
                bulk.Cancel(ref context);
                if (!answer.Done.Wait(5000) || !stop.IsCancellationRequested) throw new TimeoutException();
                break;
            }
        Marshal.ReleaseComObject(wanted);
        return answer.Items;
    }

    sealed class Collector : IPortableDevicePropertiesBulkCallback
    {
        public readonly Dictionary<string, Item> Items = new();
        public readonly ManualResetEventSlim Done = new();
        public void OnStart(ref Guid context) { }
        public void OnProgress(ref Guid context, IPortableDeviceValuesCollection results)
        {
            uint n = 0; results.GetCount(ref n);
            for (uint i = 0; i < n; i++)
            {
                results.GetAt(i, out var v);
                try { var item = Read(v, null); if (item != null) lock (Items) Items[item.Id] = item; }
                catch (COMException) { }
                Marshal.ReleaseComObject(v);
            }
        }
        public void OnEnd(ref Guid context, int status) => Done.Set();
    }

    static Item Read(IPortableDeviceValues v, string id)
    {
        id ??= String(v, PidId);
        if (id == null) return null;
        var type = Guid.Empty;
        var key = Obj(PidType);
        try { v.GetGuidValue(ref key, out type); } catch (COMException) { }
        var file = String(v, PidFileName);
        var item = new Item { Id = id, Folder = type == FolderType || type == StorageType, Name = string.IsNullOrEmpty(file) ? String(v, PidName) ?? "" : file };
        var size = Obj(PidSize);
        try { v.GetUnsignedLargeIntegerValue(ref size, out var bytes); item.Size = (long)bytes; } catch (COMException) { }
        // some phones send an empty date (year 1), which Windows cannot store
        item.Taken = Date(v, PidAuthored) ?? Date(v, PidModified) ?? Date(v, PidCreated);
        return item;
    }

    static string String(IPortableDeviceValues v, uint pid)
    {
        var key = Obj(pid);
        try
        {
            v.GetStringValue(ref key, out var p);
            var s = Marshal.PtrToStringUni(p); Marshal.FreeCoTaskMem(p);
            return s;
        }
        catch (COMException) { return null; }
    }

    static DateTime? Date(IPortableDeviceValues v, uint pid)
    {
        var key = Obj(pid);
        var value = new PropVariant();
        try
        {
            v.GetValue(ref key, out value);
            if (value.Type != 7) return null;                                   // VT_DATE
            var d = DateTime.FromOADate(BitConverter.Int64BitsToDouble((long)value.Pointer));
            return d.Year is > 1980 and < 2100 ? d : null;
        }
        catch (Exception e) when (e is COMException or ArgumentException) { return null; }
        finally { PropVariantClear(ref value); }
    }

    /// <summary>Stream one file from the phone into <paramref name="output"/>; <paramref name="moved"/> hears of every block.</summary>
    public void Download(string id, Stream output, Action<int> moved, CancellationToken stop)
    {
        var data = new Key(new Guid("E81E79BE-34F0-41BF-B53F-F1A06AE87842"), 0);
        uint best = 0;
        resources.GetStream(id, ref data, 0, ref best, out var stream);
        var read = Marshal.AllocCoTaskMem(4);
        try
        {
            int size = (int)Math.Clamp(best, 256 * 1024, 4 * 1024 * 1024);
            if (buffer.Length < size) buffer = new byte[size];
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                stream.Read(buffer, size, read);
                int n = Marshal.ReadInt32(read);
                if (n <= 0) break;
                output.Write(buffer, 0, n);
                moved?.Invoke(n);
            }
        }
        finally { Marshal.FreeCoTaskMem(read); Marshal.ReleaseComObject(stream); }
    }

    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct Key
    {
        public Guid Format; public uint Id;
        public Key(Guid format, uint id) { Format = format; Id = id; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant { public ushort Type, R1, R2, R3; public IntPtr Pointer, Extra; }

    // The interfaces below list their methods in the order of Windows' own tables; unused ones only hold their place.

    [ComImport, Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceManager
    {
        void GetDevices([In, Out, MarshalAs(UnmanagedType.LPArray)] IntPtr[] ids, ref uint count);
        void RefreshDeviceList();
        void GetDeviceFriendlyName([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr name, ref uint count);
        void GetDeviceDescription([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr name, ref uint count);
    }

    [ComImport, Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDevice
    {
        void Open([MarshalAs(UnmanagedType.LPWStr)] string id, IPortableDeviceValues client);
        void SendCommand();
        void Content(out IPortableDeviceContent content);
        void Capabilities();
        void Cancel();
        void Close();
    }

    [ComImport, Guid("6a96ed84-7c73-4480-9938-bf5af477d426"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceContent
    {
        void EnumObjects(uint flags, [MarshalAs(UnmanagedType.LPWStr)] string parent, IntPtr filter, out IEnumPortableDeviceObjectIDs list);
        void Properties(out IPortableDeviceProperties properties);
        void Transfer(out IPortableDeviceResources resources);
    }

    [ComImport, Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumPortableDeviceObjectIDs
    {
        [PreserveSig] int Next(uint wanted, [In, Out, MarshalAs(UnmanagedType.LPArray)] IntPtr[] ids, ref uint got);
    }

    [ComImport, Guid("7f6d695c-03df-4439-a809-59266beee3a6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceProperties
    {
        void GetSupportedProperties();
        void GetPropertyAttributes();
        void GetValues([MarshalAs(UnmanagedType.LPWStr)] string id, IPortableDeviceKeyCollection keys, out IPortableDeviceValues values);
    }

    [ComImport, Guid("fd8878ac-d841-4d17-891c-e6829cdb6934"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceResources
    {
        void GetSupportedResources();
        void GetResourceAttributes();
        void GetStream([MarshalAs(UnmanagedType.LPWStr)] string id, ref Key key, uint mode, ref uint bestBuffer, out IStream stream);
    }

    [ComImport, Guid("482b05c0-4056-44ed-9e0f-5e23b009da93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDevicePropertiesBulk
    {
        void QueueGetValuesByObjectList(IPortableDevicePropVariantCollection ids, IPortableDeviceKeyCollection keys, IPortableDevicePropertiesBulkCallback callback, out Guid context);
        void QueueGetValuesByObjectFormat();
        void QueueSetValuesByObjectList();
        void Start(ref Guid context);
        void Cancel(ref Guid context);
    }

    [ComImport, Guid("9deacb80-11e8-40e3-a9f3-f557986a7845"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDevicePropertiesBulkCallback
    {
        void OnStart(ref Guid context);
        void OnProgress(ref Guid context, IPortableDeviceValuesCollection results);
        void OnEnd(ref Guid context, int status);
    }

    [ComImport, Guid("6e3f2d79-4e07-48c4-8208-d8c2e5af4a99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceValuesCollection
    {
        void GetCount(ref uint count);
        void GetAt(uint index, out IPortableDeviceValues values);
    }

    [ComImport, Guid("dada2357-e0ad-492e-98db-dd61c53ba353"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceKeyCollection
    {
        void GetCount(ref uint count);
        void GetAt(uint index, ref Key key);
        void Add(in Key key);
    }

    [ComImport, Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDevicePropVariantCollection
    {
        void GetCount(ref uint count);
        void GetAt(uint index, ref PropVariant value);
        void Add(ref PropVariant value);
    }

    [ComImport, Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPortableDeviceValues
    {
        void GetCount(ref uint count);
        void GetAt();
        void SetValue();
        void GetValue(ref Key key, out PropVariant value);
        void SetStringValue(in Key key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        void GetStringValue(ref Key key, out IntPtr value);
        void SetUnsignedIntegerValue(in Key key, uint value);
        void GetUnsignedIntegerValue();
        void SetSignedIntegerValue();
        void GetSignedIntegerValue();
        void SetUnsignedLargeIntegerValue();
        void GetUnsignedLargeIntegerValue(ref Key key, out ulong value);
        void SetSignedLargeIntegerValue();
        void GetSignedLargeIntegerValue();
        void SetFloatValue();
        void GetFloatValue();
        void SetErrorValue();
        void GetErrorValue();
        void SetKeyValue();
        void GetKeyValue();
        void SetBoolValue();
        void GetBoolValue();
        void SetIUnknownValue();
        void GetIUnknownValue();
        void SetGuidValue();
        void GetGuidValue(ref Key key, out Guid value);
    }
}
