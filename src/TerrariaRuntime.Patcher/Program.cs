/*
Copyright (C) 2020 DeathCradle

This file is part of Open Terraria API v3 (OTAPI)

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program. If not, see <http://www.gnu.org/licenses/>.
*/

using System.Threading.Tasks;

namespace TerrariaRuntime.Patcher;

[MonoMod.MonoModIgnore]
static class Program
{
    static async Task Main(string[] args)
    {
        if (args is ["--audit-tiles", var assembly])
        {
            NativeTileAudit.Write(assembly);
            return;
        }
        if (args.Length != 0 && args is not ["--tile-data"] and not ["--tile-data-16"])
            throw new System.ArgumentException("Expected no arguments, --tile-data or --tile-data-16.");
        await new ServerPatcher(args.Length != 0, args is ["--tile-data-16"]).PatchAsync();
    }
}
