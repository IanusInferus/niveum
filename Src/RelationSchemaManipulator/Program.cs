//==========================================================================
//
//  File:        Program.cs
//  Location:    Niveum.RelationSchemaManipulator <Visual C#>
//  Description: 关系类型结构处理工具
//  Version:     2026.07.25.
//  Copyright(C) F.R.C.
//
//==========================================================================

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Firefly;
using Firefly.Mapping.XmlText;
using Firefly.TextEncoding;
using Firefly.Texting;
using Firefly.Texting.TreeFormat;
using Niveum.RelationSchema;
using RS = Niveum.RelationSchema;
using Niveum.RelationSchema.Sqlite;
using Niveum.RelationSchema.TSql;
using Niveum.RelationSchema.PostgreSql;
using Niveum.RelationSchema.MySql;
using Niveum.RelationSchema.CSharpLinqToEntities;
using Niveum.RelationSchema.CSharpPlain;
using Niveum.RelationSchema.CSharpMemory;
using Niveum.RelationSchema.CSharpSqlServer;
using Niveum.RelationSchema.CSharpMySql;
using Niveum.RelationSchema.CSharpPostgreSql;
using Niveum.RelationSchema.CSharpSqlite;
using Niveum.RelationSchema.CSharpKrustallos;
using Niveum.RelationSchema.CSharpCounted;
using Niveum.RelationSchema.CppPlain;
using Niveum.RelationSchema.CppMemory;
using Niveum.RelationSchema.Xhtml;

namespace Niveum.RelationSchemaManipulator
{
    public static class Program
    {
        public static int Main()
        {
            if (System.Diagnostics.Debugger.IsAttached)
            {
                return MainInner();
            }
            else
            {
                try
                {
                    return MainInner();
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ExceptionInfo.GetExceptionInfo(ex));
                    return -1;
                }
            }
        }

        public static int MainInner()
        {
            TextEncoding.WritingDefault = TextEncoding.UTF8;

            var CmdLine = CommandLine.GetCmdLine();
            var argv = CmdLine.Arguments;

            if (CmdLine.Arguments.Length != 0)
            {
                DisplayInfo();
                return -1;
            }

            if (CmdLine.Options.Length == 0)
            {
                DisplayInfo();
                return 0;
            }

            var EnableNullableDeclaration = false;
            var xs = new XmlSerializer();
            foreach (var opt in CmdLine.Options)
            {
                var optNameLower = opt.Name.ToLower();
                if ((optNameLower == "?") || (optNameLower == "help"))
                {
                    DisplayInfo();
                    return 0;
                }
                else if (optNameLower == "load")
                {
                    var args = opt.Arguments;
                    if (args.Length == 1)
                    {
                        var CookedRelationSchemaPath = args[0];
                        InvalidateSchema();
                        rsl.LoadSchema(CookedRelationSchemaPath);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "save")
                {
                    var args = opt.Arguments;
                    if (args.Length == 1)
                    {
                        var CookedRelationSchemaPath = args[0];
                        var s = GetRelationSchema();
                        var x = xs.Write(s);
                        TreeFile.WriteFile(CookedRelationSchemaPath, x);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "loadtyperef")
                {
                    var args = opt.Arguments;
                    if (args.Length == 1)
                    {
                        var SchemaPath = args[0];
                        if (Directory.Exists(SchemaPath))
                        {
                            foreach (var f in Directory.GetFiles(SchemaPath, "*.tree", SearchOption.AllDirectories).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                            {
                                InvalidateSchema();
                                rsl.LoadTypeRef(f);
                            }
                        }
                        else
                        {
                            InvalidateSchema();
                            rsl.LoadTypeRef(SchemaPath);
                        }
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "loadtype")
                {
                    var args = opt.Arguments;
                    if (args.Length == 1)
                    {
                        var SchemaPath = args[0];
                        if (Directory.Exists(SchemaPath))
                        {
                            foreach (var f in Directory.GetFiles(SchemaPath, "*.tree", SearchOption.AllDirectories).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
                            {
                                InvalidateSchema();
                                rsl.LoadType(f);
                            }
                        }
                        else
                        {
                            InvalidateSchema();
                            rsl.LoadType(SchemaPath);
                        }
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "import")
                {
                    var args = opt.Arguments;
                    if (args.Length == 1)
                    {
                        rsl.AddImport(args[0]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "nullable")
                {
                    var args = opt.Arguments;
                    if (args.Length == 0)
                    {
                        EnableNullableDeclaration = true;
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2sqlite")
                {
                    var args = opt.Arguments;
                    if (args.Length == 2)
                    {
                        RelationSchemaToSqliteCode(args[0], args[1]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2tsql")
                {
                    var args = opt.Arguments;
                    if (args.Length == 2)
                    {
                        RelationSchemaToTSqlCode(args[0], args[1]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2pgsql")
                {
                    var args = opt.Arguments;
                    if (args.Length == 2)
                    {
                        RelationSchemaToPostgreSqlCode(args[0], args[1]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2mysql")
                {
                    var args = opt.Arguments;
                    if (args.Length == 2)
                    {
                        RelationSchemaToMySqlCode(args[0], args[1]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cse")
                {
                    var args = opt.Arguments;
                    if (args.Length == 5)
                    {
                        RelationSchemaToCSharpLinqToEntitiesCode(args[0], args[1], args[2], args[3], args[4], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2csdp")
                {
                    var args = opt.Arguments;
                    if (args.Length == 2)
                    {
                        RelationSchemaToCSharpDatabasePlainCode(args[0], args[1], true, EnableNullableDeclaration);
                    }
                    else if (args.Length == 3)
                    {
                        RelationSchemaToCSharpDatabasePlainCode(args[0], args[1], Boolean.Parse(args[2]), EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2csm")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpMemoryCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2csmssql")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpSqlServerCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2csmysql")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpMySqlCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cspgsql")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpPostgreSqlCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cssqlite")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpSqliteCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cskrs")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpKrustallosCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cscw")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCSharpCountedCode(args[0], args[1], args[2], EnableNullableDeclaration);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cppdp")
                {
                    var args = opt.Arguments;
                    if (args.Length == 2)
                    {
                        RelationSchemaToCppDatabasePlainCode(args[0], args[1]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2cppm")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToCppDatabaseMemoryCode(args[0], args[1], args[2]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else if (optNameLower == "t2xhtml")
                {
                    var args = opt.Arguments;
                    if (args.Length == 3)
                    {
                        RelationSchemaToXhtml(args[0], args[1], args[2]);
                    }
                    else
                    {
                        DisplayInfo();
                        return -1;
                    }
                }
                else
                {
                    throw new ArgumentException(opt.Name);
                }
            }
            return 0;
        }

        public static void DisplayInfo()
        {
            Console.WriteLine(@"关系类型结构处理工具");
            Console.WriteLine(@"Niveum.RelationSchemaManipulator，按BSD许可证分发");
            Console.WriteLine(@"F.R.C.");
            Console.WriteLine(@"");
            Console.WriteLine(@"本工具用于从关系类型结构生成代码。");
            Console.WriteLine(@"");
            Console.WriteLine(@"用法:");
            Console.WriteLine(@"RelationSchemaManipulator (/<Command>)*");
            Console.WriteLine(@"装载类型定义和引用");
            Console.WriteLine(@"/load:<CookedRelationSchemaFile>");
            Console.WriteLine(@"保存类型定义和引用");
            Console.WriteLine(@"/save:<CookedRelationSchemaFile>");
            Console.WriteLine(@"装载类型引用");
            Console.WriteLine(@"/loadtyperef:<RelationSchemaDir|RelationSchemaFile>");
            Console.WriteLine(@"装载类型定义");
            Console.WriteLine(@"/loadtype:<RelationSchemaDir|RelationSchemaFile>");
            Console.WriteLine(@"增加命名空间引用");
            Console.WriteLine(@"/import:<NamespaceName>");
            Console.WriteLine(@"指定生成C#代码中声明nullable");
            Console.WriteLine(@"/nullable");
            Console.WriteLine(@"生成Sqlite数据库CREATE脚本");
            Console.WriteLine(@"/t2sqlite:<SqlCodePath>,<DatabaseName>");
            Console.WriteLine(@"生成T-SQL(SQL Server)数据库DROP和CREATE脚本");
            Console.WriteLine(@"/t2tsql:<SqlCodePath>,<DatabaseName>");
            Console.WriteLine(@"生成PostgreSQL数据库CREATE脚本");
            Console.WriteLine(@"/t2pgsql:<SqlCodePath>,<DatabaseName>");
            Console.WriteLine(@"生成MySQL数据库DROP和CREATE脚本");
            Console.WriteLine(@"/t2mysql:<SqlCodePath>,<DatabaseName>");
            Console.WriteLine(@"生成C#数据库Linq to Entities类型");
            Console.WriteLine(@"/t2cse:<CsCodePath>,<DatabaseName>,<EntityNamespaceName>,<ContextNamespaceName>,<ContextClassName>");
            Console.WriteLine(@"生成C#数据库简单类型");
            Console.WriteLine(@"/t2csdp:<CsCodePath>,<EntityNamespaceName>[,<WithFirefly=true>]");
            Console.WriteLine(@"生成C# Memory类型");
            Console.WriteLine(@"/t2csm:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C# SQL Server类型");
            Console.WriteLine(@"/t2csmssql:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C# MySQL类型");
            Console.WriteLine(@"/t2csmysql:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C# PostgreSQL类型");
            Console.WriteLine(@"/t2cspgsql:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C# SQLite类型");
            Console.WriteLine(@"/t2cssqlite:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C# Krustallos类型");
            Console.WriteLine(@"/t2cskrs:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C# 计时包装类型");
            Console.WriteLine(@"/t2cscw:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"生成C++数据库简单类型");
            Console.WriteLine(@"/t2cppdp:<CsCodePath>,<EntityNamespaceName>");
            Console.WriteLine(@"生成C++ Memory类型");
            Console.WriteLine(@"/t2cppm:<CsCodePath>,<EntityNamespaceName>,<ContextNamespaceName>");
            Console.WriteLine(@"CookedRelationSchemaFile 已编译过的关系类型结构Tree文件路径。");
            Console.WriteLine(@"RelationSchemaDir|RelationSchemaFile 关系类型结构Tree文件(夹)路径。");
            Console.WriteLine(@"DatabaseName 数据库名。");
            Console.WriteLine(@"SqlCodePath SQL代码文件路径。");
            Console.WriteLine(@"CsCodePath C#代码文件路径。");
            Console.WriteLine(@"EntityNamespaceName 实体命名空间名称。");
            Console.WriteLine(@"ContextNamespaceName 上下文命名空间名称。");
            Console.WriteLine(@"ContextClassName 上下文类名称。");
            Console.WriteLine(@"WithFirefly 是否使用Firefly库。");
            Console.WriteLine(@"KrustallosContextNamespaceName Krustallos上下文命名空间名称。");
            Console.WriteLine(@"MySqlContextNamespaceName MySQL上下文命名空间名称。");
            Console.WriteLine(@"");
            Console.WriteLine(@"示例:");
            Console.WriteLine(@"RelationSchemaManipulator /loadtype:DatabaseSchema /t2csd:Src\Generated\Database.cs,Example,Example.Database,Example.Database.Context,DbRoot");
        }

        private static RS.RelationSchemaLoader rsl = new RS.RelationSchemaLoader();
        private static RS.RelationSchemaLoaderResult? rslr = null;
        private static RS.RelationSchemaLoaderResult GetRelationSchemaLoaderResult()
        {
            if (rslr != null) { return rslr; }
            rslr = rsl.GetResult();
            rslr.Verify();
            return rslr;
        }
        private static RS.Schema GetRelationSchema()
        {
            return GetRelationSchemaLoaderResult().Schema;
        }
        private static void InvalidateSchema()
        {
            rslr = null;
        }

        public static void RelationSchemaToSqliteCode(String SqlCodePath, String DatabaseName)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToSqlite(DatabaseName, true);
            if (File.Exists(SqlCodePath))
            {
                var Original = Txt.ReadFile(SqlCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var SqlCodeDir = FileNameHandling.GetFileDirectory(SqlCodePath);
            if (SqlCodeDir != "" && !Directory.Exists(SqlCodeDir)) { Directory.CreateDirectory(SqlCodeDir); }
            Txt.WriteFile(SqlCodePath, Compiled);
        }

        public static void RelationSchemaToTSqlCode(String SqlCodePath, String DatabaseName)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToTSql(DatabaseName, true);
            if (File.Exists(SqlCodePath))
            {
                var Original = Txt.ReadFile(SqlCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var SqlCodeDir = FileNameHandling.GetFileDirectory(SqlCodePath);
            if (SqlCodeDir != "" && !Directory.Exists(SqlCodeDir)) { Directory.CreateDirectory(SqlCodeDir); }
            Txt.WriteFile(SqlCodePath, Compiled);
        }

        public static void RelationSchemaToPostgreSqlCode(String SqlCodePath, String DatabaseName)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToPostgreSql(DatabaseName, true);
            if (File.Exists(SqlCodePath))
            {
                var Original = Txt.ReadFile(SqlCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var SqlCodeDir = FileNameHandling.GetFileDirectory(SqlCodePath);
            if (SqlCodeDir != "" && !Directory.Exists(SqlCodeDir)) { Directory.CreateDirectory(SqlCodeDir); }
            Txt.WriteFile(SqlCodePath, Compiled);
        }

        public static void RelationSchemaToMySqlCode(String SqlCodePath, String DatabaseName)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToMySql(DatabaseName, true);
            if (File.Exists(SqlCodePath))
            {
                var Original = Txt.ReadFile(SqlCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var SqlCodeDir = FileNameHandling.GetFileDirectory(SqlCodePath);
            if (SqlCodeDir != "" && !Directory.Exists(SqlCodeDir)) { Directory.CreateDirectory(SqlCodeDir); }
            Txt.WriteFile(SqlCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpLinqToEntitiesCode(String CsCodePath, String DatabaseName, String EntityNamespaceName, String ContextNamespaceName, String ContextClassName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpLinqToEntities(DatabaseName, EntityNamespaceName, ContextNamespaceName, ContextClassName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpDatabasePlainCode(String CsCodePath, String EntityNamespaceName, Boolean WithFirefly, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpPlain(EntityNamespaceName, WithFirefly, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpMemoryCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpMemory(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpSqlServerCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpSqlServer(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpMySqlCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpMySql(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpPostgreSqlCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpPostgreSql(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpSqliteCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpSqlite(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpKrustallosCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpKrustallos(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCSharpCountedCode(String CsCodePath, String EntityNamespaceName, String ContextNamespaceName, Boolean EnableNullableDeclaration)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCSharpCounted(EntityNamespaceName, ContextNamespaceName, EnableNullableDeclaration);
            if (File.Exists(CsCodePath))
            {
                var Original = Txt.ReadFile(CsCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CsCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CsCodePath, Compiled);
        }

        public static void RelationSchemaToCppDatabasePlainCode(String CppCodePath, String EntityNamespaceName)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCppPlain(EntityNamespaceName);
            if (File.Exists(CppCodePath))
            {
                var Original = Txt.ReadFile(CppCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CppCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CppCodePath, Compiled);
        }

        public static void RelationSchemaToCppDatabaseMemoryCode(String CppCodePath, String EntityNamespaceName, String ContextNamespaceName)
        {
            var RelationSchema = GetRelationSchema();
            var Compiled = RelationSchema.CompileToCppMemory(EntityNamespaceName, ContextNamespaceName);
            if (File.Exists(CppCodePath))
            {
                var Original = Txt.ReadFile(CppCodePath);
                if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                {
                    return;
                }
            }
            var Dir = FileNameHandling.GetFileDirectory(CppCodePath);
            if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
            Txt.WriteFile(CppCodePath, Compiled);
        }

        public static void RelationSchemaToXhtml(String XhtmlDir, String Title, String CopyrightText)
        {
            var rslr = GetRelationSchemaLoaderResult();
            var CompiledFiles = rslr.CompileToXhtml(Title, CopyrightText);
            foreach (var f in CompiledFiles)
            {
                var Compiled = f.Content;
                var Path = FileNameHandling.GetPath(XhtmlDir, f.Path);
                if (File.Exists(Path))
                {
                    var Original = Txt.ReadFile(Path);
                    if (String.Equals(Compiled, Original, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                var Dir = FileNameHandling.GetFileDirectory(Path);
                if (Dir != "" && !Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); }
                Txt.WriteFile(Path, TextEncoding.UTF8, Compiled);
            }
        }
    }
}
