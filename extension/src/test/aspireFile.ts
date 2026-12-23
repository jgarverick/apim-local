import * as fs from "fs";
import * as path from "path";
import { AspireGateway } from "../core/aspire";

/** Writes `.apim-local/aspire.json` in a folder the way ApimLocal.Aspire.Hosting does: whole, then moved into place. */
export function writeAspireFile(folder: string, ...gateways: AspireGateway[]): string {
  const file = path.join(folder, ".apim-local", "aspire.json");
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file + ".tmp", JSON.stringify({ version: 1, gateways: gateways.map(g => ({ ...g, appHostProcessId: process.pid })) }));
  fs.renameSync(file + ".tmp", file);
  return file;
}
