import { readdirSync, readFileSync, statSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const packagesRoot = join(root, "GameClient", "Packages");
const localPrefix = "com.common.frame.";
const errors = [];

function readJson(path) {
    try {
        return JSON.parse(readFileSync(path, "utf8"));
    } catch (error) {
        errors.push(`${path}: ${error.message}`);
        return null;
    }
}

function collectFiles(directory, fileName) {
    if (!statSync(directory, { throwIfNoEntry: false })?.isDirectory()) return [];
    return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
        const path = join(directory, entry.name);
        if (entry.isDirectory()) return collectFiles(path, fileName);
        return entry.name.endsWith(fileName) ? [path] : [];
    });
}

const packageDirectories = readdirSync(packagesRoot, { withFileTypes: true })
    .filter(entry => entry.isDirectory() && entry.name.startsWith(localPrefix))
    .map(entry => entry.name)
    .sort();
const packages = new Map();
const assemblies = new Map();
const projectAssemblies = new Map();

for (const directory of packageDirectories) {
    const packagePath = join(packagesRoot, directory, "package.json");
    const manifest = readJson(packagePath);
    if (!manifest) continue;
    if (manifest.name !== directory)
        errors.push(`${directory}: package name '${manifest.name}' does not match its directory.`);
    for (const field of ["version", "displayName", "description", "unity"]) {
        if (typeof manifest[field] !== "string" || manifest[field].trim() === "")
            errors.push(`${directory}: '${field}' is required.`);
    }
    if (!/^\d+\.\d+\.\d+$/.test(manifest.version ?? ""))
        errors.push(`${directory}: version must use major.minor.patch.`);
    if (!manifest.unity?.startsWith("6000."))
        errors.push(`${directory}: Unity compatibility must target 6000.x.`);
    if (manifest.dependencies != null && (typeof manifest.dependencies !== "object" || Array.isArray(manifest.dependencies)))
        errors.push(`${directory}: dependencies must be an object when present.`);
    packages.set(manifest.name, { directory, manifest, path: packagePath });

    const asmdefs = collectFiles(join(packagesRoot, directory), ".asmdef");
    if (!directory.endsWith(".editor") && !directory.endsWith(".tests") && !asmdefs.some(path => path.split(/[\\/]/).includes("Runtime")))
        errors.push(`${directory}: runtime package has no Runtime/*.asmdef.`);
    for (const asmdefPath of asmdefs) {
        const asmdef = readJson(asmdefPath);
        if (!asmdef) continue;
        if (assemblies.has(asmdef.name))
            errors.push(`${asmdef.name}: duplicate assembly name in '${asmdefPath}' and '${assemblies.get(asmdef.name)}'.`);
        assemblies.set(asmdef.name, { packageName: manifest.name, path: asmdefPath, references: asmdef.references ?? [] });
    }
}

for (const asmdefPath of collectFiles(join(root, "GameClient", "Assets"), ".asmdef")) {
    const asmdef = readJson(asmdefPath);
    if (!asmdef) continue;
    if (projectAssemblies.has(asmdef.name))
        errors.push(`${asmdef.name}: duplicate project assembly name in '${asmdefPath}' and '${projectAssemblies.get(asmdef.name)}'.`);
    if (assemblies.has(asmdef.name))
        errors.push(`${asmdef.name}: project assembly in '${asmdefPath}' collides with package assembly '${assemblies.get(asmdef.name).path}'.`);
    projectAssemblies.set(asmdef.name, asmdefPath);
}

for (const [name, entry] of packages) {
    for (const [dependency, version] of Object.entries(entry.manifest.dependencies ?? {})) {
        if (!dependency.startsWith(localPrefix)) continue;
        const target = packages.get(dependency);
        if (!target) {
            errors.push(`${entry.directory}: local dependency '${dependency}' is missing.`);
            continue;
        }
        if (version !== target.manifest.version)
            errors.push(`${entry.directory}: dependency '${dependency}' requests '${version}', but the embedded package is '${target.manifest.version}'.`);
    }
}

const assemblyPackages = new Map([...assemblies].map(([name, assembly]) => [name, assembly.packageName]));
for (const [assemblyName, assembly] of assemblies) {
    const entry = packages.get(assembly.packageName);
    for (const reference of assembly.references) {
        if (projectAssemblies.has(reference))
            errors.push(`${assembly.path}: package assembly '${assemblyName}' cannot reference project assembly '${reference}' from '${projectAssemblies.get(reference)}'.`);
        if (reference.startsWith("Frame.") && !assemblyPackages.has(reference))
            errors.push(`${assembly.path}: local assembly reference '${reference}' does not exist.`);
        const referencedPackage = assemblyPackages.get(reference);
        if (!referencedPackage || referencedPackage === assembly.packageName) continue;
        if (!Object.hasOwn(entry.manifest.dependencies ?? {}, referencedPackage))
            errors.push(`${assembly.path}: assembly '${assemblyName}' references '${reference}' from '${referencedPackage}', but package.json does not declare that dependency.`);
    }
}

const visiting = new Set();
const visited = new Set();
function visit(name, path) {
    if (visiting.has(name)) {
        errors.push(`Local package dependency cycle: ${[...path, name].join(" -> ")}.`);
        return;
    }
    if (visited.has(name)) return;
    visiting.add(name);
    const entry = packages.get(name);
    for (const dependency of Object.keys(entry?.manifest.dependencies ?? {})) {
        if (dependency.startsWith(localPrefix) && packages.has(dependency))
            visit(dependency, [...path, name]);
    }
    visiting.delete(name);
    visited.add(name);
}
for (const name of packages.keys()) visit(name, []);

const lock = readJson(join(packagesRoot, "packages-lock.json"));
if (lock?.dependencies) {
    for (const [name, entry] of packages) {
        const locked = lock.dependencies[name];
        if (!locked || !String(locked.version).startsWith("file:"))
            errors.push(`${name}: packages-lock.json must contain the embedded package as a file dependency.`);
    }
} else {
    errors.push("packages-lock.json is missing or invalid.");
}

if (errors.length > 0) {
    console.error(errors.join("\n"));
    process.exitCode = 1;
} else {
    console.log(`Package governance passed: ${packages.size} packages, ${assemblies.size + projectAssemblies.size} assemblies.`);
}
