// -----------------------------------------------------------------------------
// 文件: XamlStyleSetterTests.cs
// 层级: 测试 — WPF 端
// 作用: 锁住「样式里的 Setter 只设可写的依赖属性」。
//
// 为什么值得测:
//   Setter 设了普通 CLR 属性（如 Window.WindowStartupLocation），编译照过；
//   运行到第一次用这个样式时整份样式加载失败，报的却是「找不到资源 SF.Style.DialogWindow」。
//   弹窗统一外框那次就是这样：所有弹窗一弹即退——全局异常处理也用同一个弹窗报错，
//   再抛一次，进程直接退出。单元测试与编译都拦不住，只有真弹一次才知道。
//
//   本工程跑不起界面（见 csproj 头注释），所以这里不加载 XAML，只把它当 XML 读：
//   找出每个 Setter 作用的类型，用反射确认它设的是一个可写的依赖属性。
//   带 TargetName 的 Setter 作用在模板里某个具名元素上，类型要进模板里找，不在本测试范围。
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Markup;
using System.Xml;
using System.Xml.Linq;
using CommunicationKernel.UI.Wpf.Views.Controls;

namespace CommunicationKernel.Tests.Wpf;

[TestClass]
public class XamlStyleSetterTests
{
    private const string PresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [TestMethod]
    public void 所有样式的Setter_设的都是可写的依赖属性()
    {
        string root = Path.Combine(RepoRoot(), "CommunicationKernel.UI.Wpf");
        var problems = new List<string>();
        int checkedCount = 0;

        foreach (string file in Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, file);
            string top = rel.Split(Path.DirectorySeparatorChar)[0];
            if (top is "bin" or "obj")
                continue;
            checkedCount += Check(XDocument.Load(file, LoadOptions.SetLineInfo), rel, problems);
        }

        // 一个都没查到多半是路径不对，不能当作通过
        Assert.IsGreaterThan(100, checkedCount, $"只检查到 {checkedCount} 个 Setter，多半是没找到 XAML 文件：{root}");
        Assert.IsEmpty(problems, Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [TestMethod]
    public void 检查器_认得出设了普通属性的Setter()
    {
        // 就是出过事的那一行
        const string xaml = """
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <Style TargetType="Window">
                    <Setter Property="WindowStyle" Value="None"/>
                    <Setter Property="WindowStartupLocation" Value="CenterOwner"/>
                </Style>
            </ResourceDictionary>
            """;
        var problems = new List<string>();

        int n = Check(XDocument.Parse(xaml, LoadOptions.SetLineInfo), "snippet", problems);

        Assert.AreEqual(2, n);
        Assert.HasCount(1, problems);
        StringAssert.Contains(problems[0], "WindowStartupLocation");
    }

    /// <summary>检查一份 XAML 里所有不带 TargetName 的 Setter；返回检查了几个，问题写进 <paramref name="problems"/>。</summary>
    private static int Check(XDocument doc, string file, List<string> problems)
    {
        int n = 0;
        foreach (XElement setter in doc.Descendants(XName.Get("Setter", PresentationNs)))
        {
            if (setter.Attribute("TargetName") is not null)
                continue;
            string? property = (string?)setter.Attribute("Property");
            if (property is null)
                continue;
            n++;
            string where = $"{file}:{((IXmlLineInfo)setter).LineNumber} Property=\"{property}\"";

            // 限定写法（Owner.Prop、prefix:Owner.Prop、(Owner.Prop)）按 Owner 找；
            // 否则按最近的 Style / ControlTemplate 的 TargetType 找
            string name = property.Trim('(', ')');
            Type? owner;
            int dot = name.LastIndexOf('.');
            if (dot >= 0)
            {
                owner = ResolveType(setter, name[..dot]);
                name = name[(dot + 1)..];
            }
            else
            {
                XElement? scope = setter.Ancestors().FirstOrDefault(a =>
                    a.Name.NamespaceName == PresentationNs && a.Name.LocalName is "Style" or "ControlTemplate" or "DataTemplate");
                string? targetType = scope?.Name.LocalName == "DataTemplate" ? null : (string?)scope?.Attribute("TargetType");
                if (targetType is null)
                {
                    problems.Add(where + "：看不出它作用在什么类型上（所在样式或模板没写 TargetType）");
                    continue;
                }
                owner = ResolveType(setter, StripXType(targetType));
            }

            if (owner is null)
            {
                problems.Add(where + "：解析不出类型");
                continue;
            }
            DependencyProperty? dp = FindDependencyProperty(owner, name);
            if (dp is null)
                problems.Add(where + $"：{owner.Name}.{name} 不是依赖属性，样式里设不了（运行时整份样式加载失败），写在元素上");
            else if (dp.ReadOnly)
                problems.Add(where + $"：{owner.Name}.{name} 是只读依赖属性，样式里设不了");
        }
        return n;
    }

    /// <summary>"{x:Type controls:DialogFrame}" → "controls:DialogFrame"；本来就是类型名的原样返回。</summary>
    private static string StripXType(string value)
    {
        string v = value.Trim();
        if (v.StartsWith("{x:Type ", StringComparison.Ordinal) && v.EndsWith('}'))
            return v["{x:Type ".Length..^1].Trim();
        return v;
    }

    /// <summary>按 XAML 的命名空间前缀把类型名解析成 CLR 类型。</summary>
    private static Type? ResolveType(XElement context, string qualified)
    {
        int colon = qualified.IndexOf(':');
        string prefix = colon < 0 ? "" : qualified[..colon];
        string name = colon < 0 ? qualified : qualified[(colon + 1)..];

        XNamespace? ns = prefix.Length == 0 ? context.GetDefaultNamespace() : context.GetNamespaceOfPrefix(prefix);
        if (ns is null)
            return null;
        string uri = ns.NamespaceName;
        if (uri == PresentationNs)
            return PresentationTypes.Value.TryGetValue(name, out Type? t) ? t : null;

        // clr-namespace:X[;assembly=Y]，不写程序集的就是桌面版自己
        const string clr = "clr-namespace:";
        if (!uri.StartsWith(clr, StringComparison.Ordinal))
            return null;
        string[] parts = uri[clr.Length..].Split(';');
        Assembly asm = typeof(DialogFrame).Assembly;
        foreach (string part in parts.Skip(1))
        {
            if (part.StartsWith("assembly=", StringComparison.Ordinal))
                asm = Assembly.Load(part["assembly=".Length..]);
        }
        return asm.GetType(parts[0] + "." + name);
    }

    /// <summary>沿继承链找 <c>{name}Property</c> 静态字段——WPF 与本工程的依赖属性都按这个约定声明。</summary>
    private static DependencyProperty? FindDependencyProperty(Type owner, string name)
    {
        for (Type? t = owner; t is not null; t = t.BaseType)
        {
            FieldInfo? field = t.GetField(name + "Property", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (field?.GetValue(null) is DependencyProperty dp)
                return dp;
        }
        return null;
    }

    /// <summary>WPF 默认 XAML 命名空间里的类型，按 WPF 自己声明的 XmlnsDefinition 映射收集。</summary>
    private static readonly Lazy<Dictionary<string, Type>> PresentationTypes = new(() =>
    {
        var map = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (Assembly asm in new[] { typeof(FrameworkElement).Assembly, typeof(UIElement).Assembly, typeof(DependencyObject).Assembly })
        {
            ILookup<string?, Type> byNamespace = asm.GetExportedTypes().Where(t => !t.IsNested).ToLookup(t => t.Namespace);
            foreach (XmlnsDefinitionAttribute def in asm.GetCustomAttributes<XmlnsDefinitionAttribute>())
            {
                if (def.XmlNamespace != PresentationNs)
                    continue;
                foreach (Type t in byNamespace[def.ClrNamespace])
                    map.TryAdd(t.Name, t);
            }
        }
        return map;
    });

    /// <summary>从测试输出目录向上找到解决方案根目录。</summary>
    private static string RepoRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CommunicationKernel.slnx")))
            dir = dir.Parent;

        Assert.IsNotNull(dir, "未能从测试输出目录定位到解决方案根目录");
        return dir!.FullName;
    }
}
