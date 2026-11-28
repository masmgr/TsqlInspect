# Third-Party Notices and Acknowledgments

TsqlInspect incorporates diagnostic ideas, thresholds, and ported rules inspired by or adapted from the SQL Server community. We gratefully acknowledge the following projects and authors:

---

## Performance Studio (Erik Darling Data)

Execution plan diagnostic rules in `src/TsqlInspect/Features/Plans/ShowPlanRules.cs` are ported from [erikdarlingdata/PerformanceStudio](https://github.com/erikdarlingdata/PerformanceStudio), licensed under the MIT License.

```text
MIT License

Copyright (c) Erik Darling Data

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

---

## Community Diagnostic Practices Referenced

The health checks (`health check`), tuning diagnostics (`tune *`), and DMV presets (`sys run`) are clean-room, read-only C# / T-SQL implementations modeled on well-known community practices from:

- **SQL Server First Responder Kit** (`sp_Blitz`, `sp_BlitzIndex`, `sp_BlitzCache`, `sp_BlitzFirst`) — Brent Ozar Unlimited ([MIT License](https://github.com/BrentOzarULTD/SQL-Server-First-Responder-Kit))
- **Darling Data** (`sp_PressureDetector`, `sp_QuickieStore`) — Erik Darling ([MIT License](https://github.com/erikdarlingdata/DarlingData))
- **SQL Server Maintenance Solution** (`IndexOptimize` fragmentation thresholds) — Ola Hallengren ([MIT License](https://github.com/olahallengren/sql-server-maintenance-solution))
- **SQL Server Diagnostic Information Queries** — Glenn Berry

---

## NuGet Dependencies

TsqlInspect depends on the following NuGet packages:

- `Microsoft.Data.SqlClient` (MIT License)
- `Microsoft.SqlServer.TransactSql.ScriptDom` (MIT License)
- `System.CommandLine` (MIT License)
