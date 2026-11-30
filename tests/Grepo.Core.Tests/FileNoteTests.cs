using Grepo.Core.Code;

namespace Grepo.Core.Tests;

public class FileNoteTests
{
    [Fact]
    public void CSharp_summary_above_the_first_type_with_cref_kept()
    {
        var text = """
using System;

namespace Units;

/// <summary>
/// Registry of every <see cref="EngineeringUnit"/> by symbol. Thread-safe after the static constructor.
/// </summary>
[Serializable]
public static class UnitCatalog
{
}
""";
        Assert.Equal("Registry of every EngineeringUnit by symbol.", FileNote.Doc(text, "csharp", 9));
    }

    [Fact]
    public void Python_module_docstring_first_sentence()
    {
        var text = "#!/usr/bin/env python\n# -*- coding: utf-8 -*-\n\"\"\"Load Contoso allocation tables from the API. Retries on 429.\n\nMore text.\n\"\"\"\nimport requests\n";
        Assert.Equal("Load Contoso allocation tables from the API.", FileNote.Doc(text, "python", 7));
    }

    [Fact]
    public void JsDoc_tags_are_dropped()
    {
        var text = "import x from 'y';\n\n/**\n * Formats a value with its unit, e.g. 12.5 psi.\n * @param {number} v the value\n */\nexport function formatValue(v) {}\n";
        Assert.Equal("Formats a value with its unit, e.g. 12.5 psi.", FileNote.Doc(text, "javascript", 7));
    }

    [Fact]
    public void A_licence_header_is_not_a_description()
    {
        var text = "// Copyright (c) Microsoft Corporation. All rights reserved.\n// Licensed under the MIT License.\n\nnamespace X;\npublic class Y {}\n";
        Assert.Null(FileNote.Doc(text, "csharp", 5));
    }

    [Fact]
    public void PowerShell_synopsis()
    {
        var text = "<#\n.SYNOPSIS\n  Starts the tracker server on port 8011.\n.DESCRIPTION\n  Long text.\n#>\nparam()\n";
        Assert.Equal("Starts the tracker server on port 8011.", FileNote.Doc(text, "powershell", null));
    }

    [Fact]
    public void A_secret_in_the_doc_is_redacted()
    {
        var text = "\"\"\"Connects with password=hunter2 to the test server.\"\"\"\n";
        var doc = FileNote.Doc(text, "python", null)!;
        Assert.DoesNotContain("hunter2", doc);
        Assert.Contains("[redacted]", doc);
    }

    [Fact]
    public void No_comment_no_doc()
    {
        Assert.Null(FileNote.Doc("public class A { }\n", "csharp", 1));
        Assert.Null(FileNote.Doc("", "python", null));
    }

    [Fact]
    public void Outline_names_top_level_types_with_member_counts()
    {
        var defs = new List<FileNote.Def>
        {
            new("Units", "module", 1, null),
            new("UnitCatalog", "class", 3, "Units"),
            new("Get", "method", 5, "UnitCatalog"),
            new("IsRegistered", "method", 9, "UnitCatalog"),
            new("Entry", "class", 12, "UnitCatalog"),               // nested: not top-level
            new("UnitCatalogExtensions", "class", 20, "Units"),
            new("ToPsi", "method", 22, "UnitCatalogExtensions"),
        };
        Assert.Equal("class UnitCatalog (2 members); class UnitCatalogExtensions (1 member)", FileNote.Outline(defs, test: false));
    }

    [Fact]
    public void Outline_of_a_script_lists_functions_and_marks_tests()
    {
        var defs = new List<FileNote.Def>
        {
            new("RATE", "constant", 1, null),
            new("load", "function", 3, null), new("save", "function", 9, null), new("check", "function", 12, null),
            new("plot", "function", 15, null), new("main", "function", 20, null),
        };
        Assert.Equal("functions: load, save, check, plot +1 more", FileNote.Outline(defs, test: false));
        Assert.Equal("tests: function: test_load", FileNote.Outline(new[] { new FileNote.Def("test_load", "function", 1, null) }, test: true));
        Assert.Null(FileNote.Outline(Array.Empty<FileNote.Def>(), test: false));
    }

    [Fact]
    public void Note_withholds_the_doc_for_a_restricted_file_in_agent_view()
    {
        Assert.Equal("Reads X. — class A", Grepo.Core.Store.CatalogStore.ComposeNote("Reads X.", "class A", withheldDoc: false));
        Assert.Equal("class A", Grepo.Core.Store.CatalogStore.ComposeNote("Reads X.", "class A", withheldDoc: true));
        Assert.Null(Grepo.Core.Store.CatalogStore.ComposeNote("Reads X.", null, withheldDoc: true));
    }
}
