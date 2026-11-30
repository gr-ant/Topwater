# Third-party notices

Topwater is written from scratch (see the clean-room note in
[spec/README.md](https://github.com/gr-ant/Topwater/blob/main/spec/README.md)). The sections below are the places where
it reproduces material from another project.

## jq

`jq --help` in Topwater prints the opening of jq 1.7.1's own help text (the usage lines, the description and the
example), kept in [spec/commands/jq.json](https://github.com/gr-ant/Topwater/blob/main/spec/commands/jq.json). jq is
distributed under the MIT license:

```
Copyright (C) 2012 Stephen Dolan

Permission is hereby granted, free of charge, to any person obtaining
a copy of this software and associated documentation files (the
"Software"), to deal in the Software without restriction, including
without limitation the rights to use, copy, modify, merge, publish,
distribute, sublicense, and/or sell copies of the Software, and to
permit persons to whom the Software is furnished to do so, subject to
the following conditions:

The above copyright notice and this permission notice shall be
included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## Semantic Kernel

The repository's `.editorconfig` (C# formatting and naming rules, used only while building) is adapted from
[Semantic Kernel](https://github.com/microsoft/semantic-kernel)'s. Semantic Kernel is distributed under the MIT
license:

```
Copyright (c) Microsoft Corporation.

Permission is hereby granted, free of charge, to any person obtaining
a copy of this software and associated documentation files (the
"Software"), to deal in the Software without restriction, including
without limitation the rights to use, copy, modify, merge, publish,
distribute, sublicense, and/or sell copies of the Software, and to
permit persons to whom the Software is furnished to do so, subject to
the following conditions:

The above copyright notice and this permission notice shall be
included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
```

## SQLite and SQLitePCLRaw

The `Topwater.Sqlite` package (C# only) runs [SQLite](https://sqlite.org/), which is in the public domain, through
[SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) (`SQLitePCLRaw.bundle_e_sqlite3`, Copyright 2014-2025
SourceGear, LLC, under the Apache License 2.0, https://www.apache.org/licenses/LICENSE-2.0). Both are NuGet dependencies
of that package; Topwater copies no code from them. The short error and warning messages `sqlite3` prints (such as
`Error: in prepare, ...` and `Parse error near line N: ...`) match those of SQLite's own command-line shell, which is
also in the public domain; its help text is Topwater's own.
