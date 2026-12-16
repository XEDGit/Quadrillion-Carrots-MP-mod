using System.Reflection; using System.Runtime.InteropServices; using System.Runtime.CompilerServices;
unsafe static class X{
 [DllImport("kernel32",CharSet=CharSet.Unicode)] static extern nint LoadLibraryExW(string p,nint f,uint fl);
 [DllImport("kernel32")] static extern nint GetProcAddress(nint m,[MarshalAs(UnmanagedType.LPStr)]string n);
 static List<nint> T=new();
 [UnmanagedCallersOnly] static int Create(nint t,nint d,nint* o){*o=t;T.Add(t);return 0;} [UnmanagedCallersOnly] static int Ok(nint t)=>0;
 static void Main(string[] a){ var g=a[0]; var M=LoadLibraryExW(g+"\\GameAssembly.dll",0,8); nint U(string s)=>Marshal.StringToCoTaskMemUTF8(s);
  ((delegate* unmanaged<nint,void>)GetProcAddress(M,"il2cpp_set_data_dir"))(U(g+"\\Quadrillion_Carrots_Data\\il2cpp_data")); ((delegate* unmanaged<nint,int>)GetProcAddress(M,"il2cpp_init"))(U("x"));
  var A=Assembly.LoadFrom(a[1]); var BF=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic; Type Q(string n)=>A.GetType("Qcmp."+n)!;
  var apiT=Q("HostApi"); object api=Activator.CreateInstance(apiT)!; var h=GCHandle.Alloc(new byte[64],GCHandleType.Pinned);
  nint* raw=(nint*)h.AddrOfPinnedObject(); raw[0]=1; raw[1]=(nint)(delegate* unmanaged<nint,nint,nint*,int>)&Create; for(int i=2;i<5;i++) raw[i]=(nint)(delegate* unmanaged<nint,int>)&Ok;
  Q("Hooks").GetField("Api",BF)!.SetValue(null,Marshal.PtrToStructure((nint)raw,apiT));
  void Run(Type t,MethodInfo m,object?[] p){ int k=T.Count; try{ m.Invoke(null,p); Console.WriteLine($"ok   {t.Name}.{m.Name} hooks+{T.Count-k}"); }catch(Exception e){ var x=e.InnerException??e; Console.WriteLine($"FAIL {t.Name}.{m.Name}: {x.GetType().Name} {x.Message}"); } Console.Out.Flush(); }
  foreach(var n in new[]{"TryBind"}){var m=Q("Il2Cpp").GetMethod(n,BF); if(m!=null) Run(Q("Il2Cpp"),m,m.GetParameters().Length==0?[]:[M]);}
  Run(Q("Il2Cpp"),Q("Il2Cpp").GetMethod("LoadImages",BF)!,[]); Run(Q("Names"),Q("Names").GetMethod("Load",BF)!,[]); Run(Q("Unity"),Q("Unity").GetMethod("Init",BF)!,[]);
  foreach(var tn in new[]{"Sync","Menu","Unity","Chat","ChatUi","Avatar","RemoteAvatar","Probe"}){ var t=Q(tn); if(t==null) continue; foreach(var m in t.GetMethods(BF).Where(m=>m.Name.StartsWith("Init")&&m.GetParameters().Length==0).OrderBy(m=>m.Name=="Init"?0:1)) Run(t,m,[]); }
  var names=new Dictionary<nint,string>(); { var im=(nint)((System.Collections.IDictionary)Q("Il2Cpp").GetField("Images",BF)!.GetValue(null)!)["Assembly-CSharp.dll"]!; for(nuint j=0;j<((delegate* unmanaged<nint,nuint>)GetProcAddress(M,"il2cpp_image_get_class_count"))(im);j++){var k=((delegate* unmanaged<nint,nuint,nint>)GetProcAddress(M,"il2cpp_image_get_class"))(im,j); nint it=0,mm; while((mm=((delegate* unmanaged<nint,nint*,nint>)GetProcAddress(M,"il2cpp_class_get_methods"))(k,&it))!=0) names[*(nint*)mm]=Marshal.PtrToStringUTF8(((delegate* unmanaged<nint,nint>)GetProcAddress(M,"il2cpp_class_get_name"))(k))+"."+Marshal.PtrToStringUTF8(((delegate* unmanaged<nint,nint>)GetProcAddress(M,"il2cpp_method_get_name"))(mm)); } } string Name(long t)=>names.GetValueOrDefault((nint)t,"?");
  int pe=*(int*)(M+60); int ns=*(short*)(M+pe+6),os=*(short*)(M+pe+20); byte* s0=(byte*)(M+pe+24+os); var set=new Dictionary<long,int>(); foreach(var t in T) set[t]=0;
  for(int i=0;i<ns;i++){ var s=s0+40*i; if((*(uint*)(s+36)&0x20000000)==0) continue; byte* b=(byte*)M+*(uint*)(s+12); uint n=*(uint*)(s+8); for(uint q=0;q+5<n;q++) if(b[q]==0xE8||b[q]==0xE9){ long to=(long)(b+q+5)+*(int*)(b+q+1); if(set.TryGetValue(to,out var c)) set[to]=c+1; } }
  Console.WriteLine("callers:"); foreach(var(t,c) in set) Console.WriteLine($"{Name(t)} {c}"); Console.Out.Flush(); Environment.Exit(0);
 }}
