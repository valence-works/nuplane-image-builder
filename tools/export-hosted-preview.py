#!/usr/bin/env python3
"""Export the guided site from two real runs of the local Docker workbench."""

import hashlib
import http.client
import io
import json
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
import time
from urllib.request import Request, urlopen
from uuid import uuid4
from zipfile import ZipFile, ZIP_DEFLATED


ROOT = Path(__file__).resolve().parents[1]
WEB = ROOT / "src/Nuplane.ImageBuilder.Web"
OUTPUT = ROOT / ".artifacts/hosted-preview/site"
API = "http://127.0.0.1:5187/api"


def request(path, post=False, data=None):
    headers = {"X-Nuplane-Workbench": "1"}
    if data is not None:
        headers["Content-Type"] = "application/json"
    body = None if data is None else json.dumps(data).encode()
    command = Request(API + path, data=body, headers=headers, method="POST" if post else "GET")
    with urlopen(command, timeout=15) as response:
        return response.read()


def api(path, post=False, data=None):
    return json.loads(request(path, post, data))


def wait_for(job, expected):
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        state = api("/jobs/" + job)
        if state["phase"] == expected:
            return state
        if state["phase"] in {"failed", "cancelled"}:
            raise RuntimeError(state.get("error") or state["phase"])
        time.sleep(.5)
    raise RuntimeError(f"Timed out waiting for the {expected} phase.")


def docker(*arguments, **kwargs):
    return subprocess.run(["docker", *arguments], capture_output=True, timeout=20, **kwargs)


class BufferedSocket:
    def __init__(self, response):
        self.response = response

    def makefile(self, *_):
        return io.BytesIO(self.response)


def probe(image):
    name = "nuplane-hosted-recording-" + uuid4().hex
    docker("run", "--detach", "--pull", "never", "--network", "none", "--name", name,
           "--platform", image["platform"], image["imageId"], check=True)
    try:
        for _ in range(14):
            ready = docker("exec", name, "dotnet", "/app/CShells.Host.dll", "--health-probe")
            if ready.returncode == 0:
                break
            time.sleep(.5)
        else:
            raise RuntimeError("The recorded image did not become ready.")

        raw = docker("exec", name, "bash", "-c",
                     "exec 3<>/dev/tcp/127.0.0.1/8080; "
                     "printf 'GET /demo/hello HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3; "
                     "cat <&3", check=True).stdout
        response = http.client.HTTPResponse(BufferedSocket(raw))
        response.begin()
        return {"status": response.status, "body": response.read().decode()}
    finally:
        docker("rm", "-fv", name, check=True)


def export_recipe(identifier, filename):
    original = request("/jobs/" + identifier + "/export")
    with ZipFile(io.BytesIO(original)) as source, ZipFile(OUTPUT / filename, "w", ZIP_DEFLATED) as archive:
        recipe = json.loads(source.read("recipe.json"))
        recipe["baseImage"] = "cshells-host:local"
        archive.writestr("recipe.json", json.dumps(recipe, indent=2) + "\n")
        for filename in ("NuGet.Config", "shells.json"):
            archive.writestr(filename, source.read(filename))
        for filename in source.namelist():
            if filename.startswith("uploads/") and filename.endswith(".nupkg") and filename.count("/") == 1:
                archive.writestr(filename, source.read(filename))
        archive.writestr("README.txt", "Nuplane Image Builder · Hello profile\n\n"
                         "Build the stock image as cshells-host:local using the repo quickstart.\n"
                         "Then plan recipe.json and build the resulting lock with the CLI.\n"
                         "https://github.com/valence-works/nuplane-image-builder#try-the-sample\n")


def upload_example(workspace, sample):
    with TemporaryDirectory(prefix="nuplane-hello-") as feed:
        subprocess.run(["dotnet", "pack", "examples/HelloFeature", "--output", feed, "--nologo"],
                       cwd=ROOT, check=True, timeout=90)
        archive = Path(feed) / f"{sample['id']}.{sample['version']}.nupkg"
        boundary = uuid4().hex
        part = (f"--{boundary}\r\n"
                f'Content-Disposition: form-data; name="package"; filename="{archive.name}"\r\n'
                "Content-Type: application/octet-stream\r\n\r\n").encode()
        body = part + archive.read_bytes() + f"\r\n--{boundary}--\r\n".encode()
        upload = Request(API + f"/workspaces/{workspace}/uploads", data=body, headers={
            "X-Nuplane-Workbench": "1", "Content-Type": f"multipart/form-data; boundary={boundary}"
        })
        with urlopen(upload, timeout=15) as response:
            return json.loads(response.read())


def record(workspace, package, hello):
    example = api("/example")
    settings = json.loads(example["shells"])
    settings["CShells"]["Shells"]["default"]["Features"]["Hello"] = hello
    variant = "enabled" if hello else "disabled"
    example["shells"] = json.dumps(settings, indent=2) + "\n"
    example["imageTag"] = "nuplane-workbench/hello-recording:" + variant
    example["packages"] = [package]
    example["example"] = False
    job = api(f"/workspaces/{workspace}/plan", post=True, data=example)["id"]
    wait_for(job, "planned")
    api("/jobs/" + job + "/build", post=True)
    result = wait_for(job, "complete")
    endpoint = probe(result["image"])
    if endpoint["status"] != (200 if hello else 404):
        raise RuntimeError(f"Unexpected response for the {variant} feature: {endpoint['status']}")
    if hello and endpoint["body"] != "Hello from a NuGet feature.":
        raise RuntimeError("The Hello sample returned an unexpected response.")
    filename = f"hello-{variant}-recipe.zip"
    export_recipe(job, filename)
    print(f"Recorded Hello {variant}: HTTP {endpoint['status']}.")
    plan = result["plan"]
    docker_export = next((line for line in result["logs"]
                          if re.fullmatch(r"#\d+ exporting manifest list sha256:[a-f0-9]{64}(?: done)?", line)),
                         f"Docker exported {result['image']['imageId']}.")
    return {
        "plan": {key: plan[key] for key in ("baseImageId", "platform", "packages")},
        "cargo": result["cargo"],
        "imageId": result["image"]["imageId"],
        "endpoint": endpoint,
        "download": filename,
        "logs": [
            f"Resolved {len(plan['packages'])} locked package archives.",
            "Building the image from the reviewed lock.",
            docker_export,
            "Starting the image with networking disabled for verification.",
            "The image passed its health check with networking disabled.",
        ],
    }


def write_site_assets(output):
    output.mkdir(parents=True, exist_ok=True)
    hosted = WEB / "HostedPreview"
    shared = WEB / "wwwroot"
    html = (hosted / "index.html").read_text(encoding="utf-8")
    # Publish fresh URLs with the HTML so cached styles and scripts cannot be mixed with a new page.
    for source in (hosted / "preview.css", hosted / "preview.js", shared / "styles.css", shared / "theme.js"):
        content = source.read_bytes()
        digest = hashlib.sha256(content).hexdigest()[:12]
        name = f"{source.stem}.{digest}{source.suffix}"
        (output / name).write_bytes(content)
        html = html.replace(f'"{source.name}"', f'"{name}"')
    (output / "index.html").write_text(html, encoding="utf-8")
    for image in ("harbor-day.jpg", "harbor.jpg"):
        shutil.copyfile(shared / image, output / image)


def main():
    write_site_assets(OUTPUT)
    sample = api("/example")["packages"][0]
    workspace = uuid4()
    package = upload_example(workspace, sample)
    data = {"sample": {key: sample[key] for key in ("id", "version")},
            "enabled": record(workspace, package, True), "disabled": record(workspace, package, False)}
    if data["enabled"]["plan"] != data["disabled"]["plan"]:
        raise RuntimeError("The sample must use the same base and exact package archives in both runs.")
    (OUTPUT / "preview-data.json").write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    print(f"Static preview ready at {OUTPUT}")


if __name__ == "__main__":
    main()
