"""Check declared project edges, including references the compiler optimizes away."""
from pathlib import Path
from xml.etree import ElementTree

ALLOWED = {
    "Domain": set(),
    "Contracts": set(),
    "Application": {"Domain"},
    "Publisher": {"Contracts"},
    "Publisher.EntityFrameworkCore": {"Publisher"},
    "Infrastructure": {"Domain", "Application", "Contracts"},
    "Admin": {"Application", "Infrastructure", "Publisher"},
    "Webhooks": {"Infrastructure"},
    "Worker": {"Domain", "Application", "Infrastructure"},
}


def validate(project):
    layer = project.stem.removeprefix("MessageBridge.")
    root = ElementTree.parse(project)
    if layer not in ALLOWED:
        yield f"Declare the allowed dependencies for {project}"
        return
    allowed = {project.parents[1] / f"MessageBridge.{item}/MessageBridge.{item}.csproj" for item in ALLOWED[layer]}
    for reference in root.iter("ProjectReference"):
        if "Include" not in reference.attrib:
            continue
        target = (project.parent / reference.attrib["Include"].replace("\\", "/")).resolve()
        if target not in allowed:
            yield f"{layer} cannot depend on {target.name}"
    for package in root.iter("PackageReference"):
        name = package.attrib.get("Include", "")
        if layer in {"Domain", "Application", "Contracts"} and name.casefold().startswith(
            ("microsoft.entityframeworkcore", "npgsql", "masstransit", "wolverinefx", "microsoft.aspnetcore")
        ):
            yield f"{layer} cannot depend on {name}"


if __name__ == "__main__":
    source = Path(__file__).resolve().parents[2] / "src/backend/src"
    failures = [message for project in source.glob("**/*.csproj") if "obj" not in project.parts for message in validate(project)]
    if failures:
        raise SystemExit("\n".join(failures))
