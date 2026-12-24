#!/usr/bin/env python3
"""Validate the parsed CI verification commands against the repository solution."""

import argparse
import copy
import json
from pathlib import Path
import re
import shlex
import unittest

import yaml

SOLUTION = "Boutquin.MarketData.Adapter.slnx"
# PR Verify runs on Linux in a private repository and on three systems where the runners are free. Nothing is published without all three.
SYSTEMS = """${{ fromJSON((inputs.systems == 'all' || inputs.qualification_version || !github.event.repository.private) && '["ubuntu-latest", "macos-latest", "windows-latest"]' || format('["{0}"]', inputs.systems || 'ubuntu-latest')) }}"""
VERIFICATION_COMMANDS = {"restore", "build", "test", "pack", "format"}
DOTNET_VERIFICATION = re.compile(
    r"(?:^|[\s;(])dotnet\s+(?:restore|build|test|pack|format)\b",
    re.IGNORECASE,
)


def violations(document):
    errors = []
    commands = []
    for job in document.get("jobs", {}).values():
        for step in job.get("steps", []):
            for line in step.get("run", "").replace("\\\n", " ").splitlines():
                stripped = line.strip()
                if not stripped or stripped.startswith("#") or not DOTNET_VERIFICATION.search(stripped):
                    continue
                if not stripped.startswith("dotnet "):
                    errors.append(f"Unsupported wrapped dotnet verification command: {stripped}")
                    continue
                try:
                    words = shlex.split(stripped, comments=True)
                except ValueError as error:
                    errors.append(f"Malformed dotnet verification command: {stripped} ({error})")
                    continue
                if len(words) < 2 or words[1] not in VERIFICATION_COMMANDS:
                    continue
                commands.append(words)
                if SOLUTION not in words:
                    errors.append(f"Missing explicit solution: {stripped}")
    if not commands:
        errors.append("No dotnet verification commands found")
    return errors


def dependency_violations(document, lock, filename):
    """Require the private feed before every cold solution restore."""
    errors = []
    private_workflow = filename == "qualify-patch-private.yml"
    verified_workflow = private_workflow or filename == "pr-verify.yml"
    for job in document.get("jobs", {}).values():
        steps = job.get("steps", [])
        for index, step in enumerate(steps):
            run = step.get("run", "")
            if not re.search(r"\bdotnet\s+restore\b", run):
                continue
            earlier = steps[:index]
            if verified_workflow and "if" in step:
                errors.append("Restore must execute unconditionally")
            prepared = bool(lock.get("preparedPackages") or lock.get("privateReleaseAssets"))
            restore_commands = [
                shlex.split(line.strip(), comments=True) for line in run.replace("\\\n", " ").splitlines()
                if line.strip().startswith("dotnet restore ")
            ]
            if not restore_commands:
                errors.append("Missing direct solution restore command")
            for words in restore_commands:
                if words.count("--configfile") != 1 or words.index("--configfile") + 1 == len(words):
                    errors.append("Restore must name exactly one dependency source configuration")
                    continue
                config = words[words.index("--configfile") + 1]
                if "--no-http-cache" not in words:
                    errors.append("Restore must disable the HTTP cache")
                if config == "nuget.ci.config" and not prepared:
                    continue
                if config not in {"artifacts/ci.nuget.config", "artifacts/prepared.nuget.config"}:
                    errors.append("Restore must use the exact admitted dependency source configuration")
                    continue
                expected_prepare = f"python3 scripts/prepared-dependencies.py --ci-config {config}"
                if not any(s.get("run") == expected_prepare and "if" not in s for s in earlier):
                    errors.append("Restore requires the exact unconditional prepared configuration before restore")
            # The only intentionally unlocked restore regenerates locks in the explicit private preparation mode.
            if any("--locked-mode" not in words for words in restore_commands):
                parts = run.splitlines()
                prepare_mode = (private_workflow and step.get("env", {}).get("PREPARE_LOCKS") == "${{ inputs.prepare_locks }}"
                                and len(parts) == 5
                                and parts[0].strip() == 'if [[ "$PREPARE_LOCKS" == "true" ]]; then'
                                and parts[2].strip() == "else" and parts[4].strip() == "fi"
                                and len(restore_commands) == 2
                                and "--force-evaluate" in restore_commands[0]
                                and "--locked-mode" not in restore_commands[0]
                                and "--locked-mode" in restore_commands[1])
                if not prepare_mode:
                    errors.append("Restore must use committed locks outside explicit lock preparation")
            checkouts = [s.get("with", {}) for s in earlier if s.get("uses", "").startswith("actions/checkout@")]
            if lock.get("packages") and not any(
                checkout.get("repository") == lock["repository"]
                and checkout.get("ref") == lock["revision"]
                and checkout.get("path") == "artifacts/dependency-source"
                and checkout.get("ssh-key") == "${{ secrets.DEPENDENCY_SOURCE_SSH_KEY }}"
                and checkout.get("persist-credentials") is False
                for checkout in checkouts
            ):
                errors.append("Restore requires the pinned dependency checkout with read-only key access")
            if not any(s.get("run") == "python3 scripts/check-runner-dependencies.py"
                       and (not verified_workflow or "if" not in s) for s in earlier):
                errors.append("Dependency bytes must be verified before restore")
            if not any(s.get("run") == 'python3 scripts/check-runner-dependencies.py --packages "$NUGET_PACKAGES"'
                       and (not verified_workflow or
                            (s.get("if") == "${{ !inputs.prepare_locks }}" if private_workflow else "if" not in s))
                       for s in steps[index+1:]):
                errors.append("Resolved dependency provenance must be verified after restore")
            cold = [s.get("run", "") for s in earlier if s.get("name") == "Initialize cold NuGet directories"
                    and (not verified_workflow or "if" not in s)]
            required = (
                "$RUNNER_TEMP", "$GITHUB_RUN_ID", "$GITHUB_RUN_ATTEMPT", "$GITHUB_ENV",
                "NUGET_PACKAGES=", "NUGET_HTTP_CACHE_PATH=",
                'mkdir "$DEPENDENCY_PACKAGES_PATH" "$DEPENDENCY_HTTP_CACHE_PATH"',
            )
            if len(cold) != 1 or not all(marker in cold[0] for marker in required):
                errors.append("NuGet directories must be created empty for this runner attempt before restore")
            if any("runner." in str(value) for value in job.get("env", {}).values()):
                errors.append("Runner context is unavailable in job-level env")
            if any(s.get("uses", "").startswith("actions/cache@") for s in steps):
                errors.append("Cold dependency verification must not restore a package cache")
    return errors


def gate_violations(document, filename):
    errors = []
    private_workflow = filename == "qualify-patch-private.yml"
    verified_workflow = private_workflow or filename == "pr-verify.yml"
    jobs = document.get("jobs", {})
    for job in jobs.values():
        if (verified_workflow and "if" in job) or job.get("if") is False or str(job.get("if", "")).strip() in ("false", "${{ false }}"):
            errors.append("Verification job is disabled")
        steps = job.get("steps", [])
        tests = [i for i, step in enumerate(steps) if "dotnet test " + SOLUTION in step.get("run", "")]
        if not tests or (verified_workflow and not any(
                steps[i].get("if") == "${{ !inputs.prepare_locks }}" if private_workflow else "if" not in steps[i]
                for i in tests)):
            errors.append("Full solution tests must execute")
        if private_workflow and not any(
                step.get("run") == 'python3 scripts/qualify-md4-cold.py "$MinVerVersionOverride"'
                and step.get("if") == "${{ !inputs.prepare_locks && runner.os == 'Linux' }}" for step in steps):
            errors.append("Cold package integration must execute in full private Linux qualification")
        for index, step in enumerate(steps):
            if "dotnet nuget push" in step.get("run", ""):
                if step.get("if") != "github.event_name == 'push' && github.repository == 'boutquin/Boutquin.MarketData.Adapter'":
                    errors.append("Publication requires public-repository tag-push guard")
                if not tests or tests[0] >= index:
                    errors.append("Tests must pass before publication")
    if filename == "pr-verify.yml":
        if jobs.get("build", {}).get("strategy", {}).get("matrix") != {"os": SYSTEMS}:
            errors.append("Linux must execute in a private repository, and all three platforms in the public one or when asked")
    if private_workflow:
        platforms = jobs.get("build", {}).get("strategy", {}).get("matrix", {}).get("os")
        expected = """${{ fromJSON(inputs.prepare_locks && '["ubuntu-latest"]' || '["ubuntu-latest","macos-latest","windows-latest"]') }}"""
        if platforms != expected:
            errors.append("Full private qualification must execute on all three platforms")
    return errors


GATE_STEP = {
    "name": "The tagged commit passed on Linux, macOS and Windows",
    "env": {"GITHUB_TOKEN": "${{ github.token }}"},
    "run": 'python3 eng/tested-on-three-systems.py "$(git rev-parse HEAD)"',
}


def publish_violations(document):
    """publish.yml stops before the upload unless the tagged commit is green on three platforms."""
    errors, job = [], document.get("jobs", {}).get("publish", {})
    steps = job.get("steps", [])
    uploads = [number for number, step in enumerate(steps) if "nuget push" in step.get("run", "") or "NuGet/login" in step.get("uses", "")]
    if steps.count(GATE_STEP) != 1 or not uploads or steps.index(GATE_STEP) > min(uploads):
        errors.append("Three green platforms must be required before publication")
    if job.get("permissions", {}).get("checks") != "read":
        errors.append("The publication gate must be able to read the check runs")
    if "continue-on-error" in job or set(document.get("jobs", {})) != {"publish"}:
        errors.append("Only the gated job may publish")
    return errors


class WorkflowContractTests(unittest.TestCase):
    def test_nothing_is_published_without_three_green_platforms(self):
        document = yaml.safe_load((Path(__file__).resolve().parents[1] / ".github/workflows/publish.yml").read_text(encoding="utf-8"))
        self.assertEqual([], publish_violations(document))
        gate = document["jobs"]["publish"]["steps"].index(GATE_STEP)
        for mutation in (
            lambda job: job["steps"].pop(gate),
            lambda job: job["steps"].append(job["steps"].pop(gate)),
            lambda job: job["steps"][gate].update({"continue-on-error": True}),
            lambda job: job["steps"][gate].update({"if": "false"}),
            lambda job: job["steps"][gate].update(run="echo ok"),
            lambda job: job["permissions"].pop("checks"),
        ):
            changed = copy.deepcopy(document)
            mutation(changed["jobs"]["publish"])
            self.assertTrue(publish_violations(changed))

    def test_platform_and_publication_gates_reject_disabled_or_missing_tests(self):
        root = Path(__file__).resolve().parents[1]
        workflows = [root / ".github/workflows/pr-verify.yml"]
        private_workflow = root / ".github/workflows/qualify-patch-private.yml"
        if private_workflow.is_file():
            workflows.append(private_workflow)
        for workflow in workflows:
            filename = workflow.name
            document = yaml.safe_load(workflow.read_text())
            self.assertEqual([], gate_violations(document, filename))
            mutations = ("disabled", "no-tests", "conditional-tests", "weakened")
            if filename == "qualify-patch-private.yml":
                mutations += ("no-cold", "conditional-cold")
            for mutation in mutations:
                changed = copy.deepcopy(document)
                job = next(iter(changed["jobs"].values()))
                if mutation == "disabled":
                    job["if"] = False
                elif mutation == "no-tests":
                    job["steps"] = [step for step in job["steps"] if "dotnet test" not in step.get("run", "")]
                elif mutation == "conditional-tests":
                    next(step for step in job["steps"] if "dotnet test " in step.get("run", ""))["if"] = False
                elif mutation == "weakened":
                    job["strategy"]["matrix"]["os"] = ["ubuntu-latest"]
                elif mutation == "no-cold":
                    job["steps"] = [step for step in job["steps"] if "qualify-md4-cold.py" not in step.get("run", "")]
                elif mutation == "conditional-cold":
                    next(step for step in job["steps"] if "qualify-md4-cold.py" in step.get("run", ""))["if"] = False
                self.assertTrue(gate_violations(changed, filename), (filename, mutation))

    def test_real_workflows_reject_missing_moved_or_substituted_dependency_source(self):
        root = Path(__file__).resolve().parents[1]
        lock = json.loads((root / "dependency-source.json").read_text(encoding="utf-8"))
        workflows = [root / ".github/workflows/pr-verify.yml"]
        private_workflow = root / ".github/workflows/qualify-patch-private.yml"
        if private_workflow.is_file():
            workflows.append(private_workflow)
        for workflow in workflows:
            document = yaml.safe_load(workflow.read_text(encoding="utf-8"))
            self.assertEqual([], dependency_violations(document, lock, workflow.name))
            original_steps = next(iter(document["jobs"].values()))["steps"]
            has_generator = any(s.get("run", "").startswith("python3 scripts/prepared-dependencies.py --ci-config ")
                                for s in original_steps)
            mutations = (("missing", "late", "revision") if lock.get("packages") else ())
            mutations += ("warm", "local-config", "skip-bytes", "skip-provenance", "http-cache", "unlocked",
                          "conditional-restore", "conditional-cold-cache", "conditional-bytes", "conditional-provenance")
            if has_generator:
                mutations += ("missing-generator", "late-generator", "different-generator", "conditional-generator")
            for mutation in mutations:
                with self.subTest(filename=workflow.name, mutation=mutation):
                    changed = copy.deepcopy(document)
                    job = next(iter(changed["jobs"].values()))
                    steps = job["steps"]
                    feed = next((s for s in steps if s.get("with", {}).get("repository") == lock.get("repository", "unused")), None)
                    restore = next(s for s in steps if "dotnet restore" in s.get("run", ""))
                    generator = next((s for s in steps if s.get("run", "").startswith(
                        "python3 scripts/prepared-dependencies.py --ci-config ")), None)
                    if mutation == "missing":
                        steps.remove(feed)
                    elif mutation == "late":
                        steps.remove(feed)
                        steps.append(feed)
                    elif mutation == "revision":
                        feed["with"]["ref"] = "main"
                    elif mutation == "warm":
                        cold = next(s for s in steps if s.get("name") == "Initialize cold NuGet directories")
                        cold["run"] = cold["run"].replace("$RUNNER_TEMP", "$HOME")
                    elif mutation == "local-config":
                        restore["run"] = re.sub(r"--configfile [^\s]+", "--configfile nuget.config",
                                                restore["run"], count=1)
                    elif mutation == "http-cache":
                        restore["run"] = restore["run"].replace("--no-http-cache", "", 1)
                    elif mutation == "unlocked":
                        restore["run"] = restore["run"].replace("--locked-mode", "", 1)
                    elif mutation == "conditional-restore":
                        restore["if"] = False
                    elif mutation == "conditional-cold-cache":
                        next(s for s in steps if s.get("name") == "Initialize cold NuGet directories")["if"] = False
                    elif mutation in {"conditional-bytes", "conditional-provenance"}:
                        command = "python3 scripts/check-runner-dependencies.py"
                        if mutation == "conditional-provenance":
                            command += ' --packages "$NUGET_PACKAGES"'
                        next(s for s in steps if s.get("run") == command)["if"] = False
                    elif mutation == "missing-generator":
                        steps.remove(generator)
                    elif mutation == "late-generator":
                        steps.remove(generator)
                        steps.append(generator)
                    elif mutation == "different-generator":
                        generator["run"] = generator["run"].replace(".nuget.config", "-different.nuget.config")
                    elif mutation == "conditional-generator":
                        generator["if"] = False
                    else:
                        command = "python3 scripts/check-runner-dependencies.py"
                        if mutation == "skip-provenance":
                            command += ' --packages "$NUGET_PACKAGES"'
                        steps.remove(next(s for s in steps if s.get("run") == command))
                    self.assertTrue(dependency_violations(changed, lock, workflow.name))

    def test_legacy_pinned_checkout_and_prepared_manifest_require_their_own_sources(self):
        root = Path(__file__).resolve().parents[1]
        document = yaml.safe_load((root / ".github/workflows/pr-verify.yml").read_text(encoding="utf-8"))
        steps = next(iter(document["jobs"].values()))["steps"]
        restore = next(s for s in steps if "dotnet restore" in s.get("run", ""))
        generator = next((s for s in steps if s.get("run", "").startswith(
            "python3 scripts/prepared-dependencies.py --ci-config ")), None)
        if generator is not None:
            config = generator["run"].rsplit(" ", 1)[-1]
            restore["run"] = restore["run"].replace(config, "nuget.ci.config")
            steps.remove(generator)
        self.assertEqual([], dependency_violations(document, {"packages": []}, "pr-verify.yml"))
        self.assertTrue(dependency_violations(document, {"preparedPackages": [{}], "privateReleaseAssets": [{}]}, "pr-verify.yml"))
        lock = {"packages": [{}], "repository": "owner/private-source", "revision": "a" * 40}
        self.assertTrue(dependency_violations(document, lock, "pr-verify.yml"))
        checkout = {"uses": "actions/checkout@pinned",
                    "with": {"repository": lock["repository"], "ref": lock["revision"],
                             "path": "artifacts/dependency-source",
                             "ssh-key": "${{ secrets.DEPENDENCY_SOURCE_SSH_KEY }}", "persist-credentials": False}}
        steps.insert(steps.index(restore), checkout)
        self.assertEqual([], dependency_violations(document, lock, "pr-verify.yml"))
        checkout["with"]["ref"] = "main"
        self.assertTrue(dependency_violations(document, lock, "pr-verify.yml"))

    def test_job_env_rejects_runner_context_before_scheduling(self):
        root = Path(__file__).resolve().parents[1]
        lock = json.loads((root / "dependency-source.json").read_text(encoding="utf-8"))
        for filename in ("pr-verify.yml",):
            document = yaml.safe_load((root / ".github/workflows" / filename).read_text(encoding="utf-8"))
            job = next(iter(document["jobs"].values()))
            job["env"] = {"NUGET_PACKAGES": "${{ runner.temp }}/packages"}
            self.assertIn("Runner context is unavailable in job-level env", dependency_violations(document, lock, "pr-verify.yml"))

    def test_real_yaml_requires_explicit_solution_for_each_command(self):
        for command in ("restore", "build", "test", "pack", "format whitespace", "format style", "format analyzers"):
            with self.subTest(command=command):
                good = yaml.safe_load(f"jobs:\n  build:\n    steps:\n      - run: dotnet {command} {SOLUTION}\n")
                bad = yaml.safe_load(f"jobs:\n  build:\n    steps:\n      - run: dotnet {command}\n")
                self.assertEqual([], violations(good))
                self.assertTrue(violations(bad))

    def test_empty_workflow_is_not_a_pass(self):
        self.assertTrue(violations({}))

    def test_wrapped_verification_commands_are_rejected_after_a_valid_direct_command(self):
        for wrapped in ("env CHECK=1 dotnet test", "(dotnet test)"):
            with self.subTest(wrapped=wrapped):
                document = yaml.safe_load(
                    "jobs:\n  build:\n    steps:\n"
                    f"      - run: |\n          dotnet build {SOLUTION}\n          {wrapped}\n"
                )
                self.assertEqual(
                    [f"Unsupported wrapped dotnet verification command: {wrapped}"],
                    violations(document),
                )

    def test_unrelated_multiline_shell_is_not_tokenized_as_a_dotnet_command(self):
        document = yaml.safe_load(
            "jobs:\n  publish:\n    steps:\n      - run: |\n"
            "          awk '\n"
            "            /^## \\[/{ flag=1 }\n"
            "          ' CHANGELOG.md\n"
            f"          dotnet pack {SOLUTION} --configuration Release\n"
        )

        self.assertEqual([], violations(document))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workflow", nargs="?", type=Path, default=Path(".github/workflows/pr-verify.yml"))
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        result = unittest.TextTestRunner().run(unittest.defaultTestLoader.loadTestsFromTestCase(WorkflowContractTests))
        return 0 if result.wasSuccessful() else 1
    errors = violations(yaml.safe_load(args.workflow.read_text(encoding="utf-8")))
    root = Path(__file__).resolve().parents[1]
    lock = json.loads((root / "dependency-source.json").read_text(encoding="utf-8"))
    errors += dependency_violations(yaml.safe_load(args.workflow.read_text(encoding="utf-8")), lock, args.workflow.name)
    errors += gate_violations(yaml.safe_load(args.workflow.read_text(encoding="utf-8")), args.workflow.name)
    for error in errors:
        print(error)
    if not errors:
        print(f"PASS: all dotnet verification commands name {SOLUTION}")
    return bool(errors)


if __name__ == "__main__":
    raise SystemExit(main())
