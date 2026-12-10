# Dump the coclass and its default source (event) interface from the type library
# of an ActiveX control, so event DISPIDs / IIDs are read from the system instead
# of being written from memory. -Enums dumps enum constants whose type name
# matches the regex (e.g. 'Disc').
# Usage: pwsh -File tools\dump-tlb.ps1 -Clsid {1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8} [-Enums 'Disc']
param([Parameter(Mandatory)][string]$Clsid, [string]$Enums = '')

$src = @'
using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

public static class TlbDump
{
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadRegTypeLib(ref Guid rguid, ushort major, ushort ushort_minor, int lcid, out ITypeLib tl);

    private static ITypeLib Load(string clsidStr, out Guid clsid)
    {
        clsid = new Guid(clsidStr);
        string tlid, ver;
        using (var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{" + clsid + @"}\TypeLib")) { tlid = (string)k.GetValue(null); }
        using (var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"CLSID\{" + clsid + @"}\Version")) { ver = (string)k.GetValue(null); }
        var parts = ver.Split('.');
        Guid g = new Guid(tlid);
        ITypeLib tl;
        LoadRegTypeLib(ref g, ushort.Parse(parts[0]), ushort.Parse(parts[1]), 0, out tl);
        return tl;
    }

    public static string DumpEnums(string clsidStr, string pattern)
    {
        var sb = new StringBuilder();
        Guid clsid;
        ITypeLib tl = Load(clsidStr, out clsid);
        Regex rx = new Regex(pattern);
        for (int i = 0; i < tl.GetTypeInfoCount(); i++)
        {
            ITypeInfo ti;
            tl.GetTypeInfo(i, out ti);
            string n, d, h; int hc;
            tl.GetDocumentation(i, out n, out d, out hc, out h);
            IntPtr pa;
            ti.GetTypeAttr(out pa);
            TYPEATTR ta = (TYPEATTR)Marshal.PtrToStructure(pa, typeof(TYPEATTR));
            try
            {
                // Constants may live in an enum or as "const" members of a module.
                bool kindOk = ta.typekind == TYPEKIND.TKIND_ENUM || ta.typekind == TYPEKIND.TKIND_MODULE;
                if (!kindOk || !rx.IsMatch(n)) continue;
                for (int v = 0; v < ta.cVars; v++)
                {
                    IntPtr pv;
                    ti.GetVarDesc(v, out pv);
                    VARDESC vd = (VARDESC)Marshal.PtrToStructure(pv, typeof(VARDESC));
                    try
                    {
                        string[] names = new string[1];
                        int pc;
                        ti.GetNames(vd.memid, names, 1, out pc);
                        sb.AppendLine(n + "." + names[0] + " = " + Marshal.ReadInt32(vd.desc.lpvarValue));
                    }
                    finally { ti.ReleaseVarDesc(pv); }
                }
            }
            finally { ti.ReleaseTypeAttr(pa); }
        }
        return sb.ToString();
    }

    public static string Dump(string clsidStr)
    {
        var sb = new StringBuilder();
        Guid clsid;
        ITypeLib tl = Load(clsidStr, out clsid);
        sb.AppendLine("TYPELIB loaded, typeinfos=" + tl.GetTypeInfoCount());

        for (int i = 0; i < tl.GetTypeInfoCount(); i++)
        {
            ITypeInfo ti;
            tl.GetTypeInfo(i, out ti);
            string n, d, h; int hc;
            tl.GetDocumentation(i, out n, out d, out hc, out h);
            IntPtr pa;
            ti.GetTypeAttr(out pa);
            TYPEATTR ta = (TYPEATTR)Marshal.PtrToStructure(pa, typeof(TYPEATTR));
            try
            {
                if (ta.typekind != TYPEKIND.TKIND_COCLASS || ta.guid != clsid) continue;
                sb.AppendLine("COCOASS " + n + " " + ta.guid);
                for (int j = 0; j < ta.cImplTypes; j++)
                {
                    IMPLTYPEFLAGS flags;
                    ti.GetImplTypeFlags(j, out flags);
                    int r;
                    ti.GetRefTypeOfImplType(j, out r);
                    ITypeInfo ii;
                    ti.GetRefTypeInfo(r, out ii);
                    // default source interface = the event interface of the coclass
                    bool isSource = (flags & IMPLTYPEFLAGS.IMPLTYPEFLAG_FDEFAULT) != 0
                                 && (flags & IMPLTYPEFLAGS.IMPLTYPEFLAG_FSOURCE) != 0;
                    DumpInterface(sb, ii, isSource);
                }
            }
            finally { ti.ReleaseTypeAttr(pa); }
        }
        return sb.ToString();
    }

    private static void DumpInterface(StringBuilder sb, ITypeInfo ti, bool isSource)
    {
        string n, d, h; int hc;
        ti.GetDocumentation(-1, out n, out d, out hc, out h);
        IntPtr pa;
        ti.GetTypeAttr(out pa);
        TYPEATTR ta = (TYPEATTR)Marshal.PtrToStructure(pa, typeof(TYPEATTR));
        try
        {
            sb.AppendLine("  IFACE " + (isSource ? "[SOURCE] " : "") + n + " " + ta.guid + " cFuncs=" + ta.cFuncs);
            if (!isSource) return;
            for (int f = 0; f < ta.cFuncs; f++)
            {
                IntPtr pf;
                ti.GetFuncDesc(f, out pf);
                FUNCDESC fd = (FUNCDESC)Marshal.PtrToStructure(pf, typeof(FUNCDESC));
                try
                {
                    string[] names = new string[1 + fd.cParams];
                    int pc;
                    ti.GetNames(fd.memid, names, names.Length, out pc);
                    var ps = new StringBuilder();
                    for (int p = 1; p < pc; p++)
                        ps.Append(p == 1 ? "" : ", ").Append(names[p]);
                    sb.AppendLine("    " + fd.memid + " " + names[0] + "(" + ps + ")");
                }
                finally { ti.ReleaseFuncDesc(pf); }
            }
        }
        finally { ti.ReleaseTypeAttr(pa); }
    }
}
'@

Add-Type -TypeDefinition $src -Language CSharp
if ($Enums) { [TlbDump]::DumpEnums($Clsid, $Enums) } else { [TlbDump]::Dump($Clsid) }
