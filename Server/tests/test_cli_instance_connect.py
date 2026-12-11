"""Tests for `unity-mcp instance connect` (connect trigger file)."""

from unittest.mock import patch

import pytest
from click.testing import CliRunner

from cli.commands.instance import instance


@pytest.fixture
def runner():
    return CliRunner()


@pytest.fixture
def fake_home(tmp_path, monkeypatch):
    monkeypatch.setattr("cli.commands.instance.Path.home", lambda: tmp_path)
    return tmp_path


def test_connect_writes_trigger_file(runner, fake_home):
    result = runner.invoke(instance, ["connect", "--no-wait"])
    assert result.exit_code == 0
    trigger = fake_home / ".unity-mcp" / "connect.trigger"
    assert trigger.exists()
    assert trigger.read_text(encoding="utf-8") == ""


def test_connect_writes_target_into_trigger(runner, fake_home):
    result = runner.invoke(instance, ["connect", "MyProject", "--no-wait"])
    assert result.exit_code == 0
    trigger = fake_home / ".unity-mcp" / "connect.trigger"
    assert trigger.read_text(encoding="utf-8") == "MyProject"


def test_connect_wait_succeeds_when_instance_appears(runner, fake_home):
    response = {"success": True, "instances": [
        {"project": "MyProject", "hash": "abc123"}]}
    with patch("cli.commands.instance.run_list_instances", return_value=response):
        result = runner.invoke(instance, ["connect", "MyProject"])
    assert result.exit_code == 0
    assert "MyProject@abc123" in result.output


def test_connect_wait_times_out(runner, fake_home):
    response = {"success": True, "instances": []}
    with patch("cli.commands.instance.run_list_instances", return_value=response):
        result = runner.invoke(
            instance, ["connect", "--timeout", "1"])
    assert result.exit_code == 1
    assert "Timed out" in result.output


@pytest.fixture
def no_sleep():
    with patch("cli.commands.instance.time.sleep"):
        yield


def _listing(*instances):
    return {"success": True, "instances": [{"project": p, "hash": h} for p, h in instances]}


def test_connect_wait_succeeds_when_target_connects_after_trigger(runner, fake_home, no_sleep):
    responses = [_listing(), _listing(), _listing(("MyProject", "c32df5d1d113b318"))]
    with patch("cli.commands.instance.run_list_instances", side_effect=responses):
        result = runner.invoke(instance, ["connect", "MyProject"])
    assert result.exit_code == 0, result.output
    assert "Unity connected: MyProject@c32df5d1d113b318" in result.output


def test_connect_without_target_ignores_already_connected_instances(runner, fake_home, no_sleep):
    # Another editor was connected all along: that is not the instance we triggered.
    with patch("cli.commands.instance.run_list_instances",
               return_value=_listing(("Other", "1111222233334444"))):
        result = runner.invoke(instance, ["connect", "--timeout", "1"])
    assert result.exit_code == 1
    assert "Timed out" in result.output


def test_connect_target_must_match_whole_name(runner, fake_home, no_sleep):
    # "Tank" is a substring of "cb-tank" but names it no more than the Editor does.
    with patch("cli.commands.instance.run_list_instances",
               return_value=_listing(("cb-tank", "1111222233334444"))):
        result = runner.invoke(instance, ["connect", "Tank", "--timeout", "1"])
    assert result.exit_code == 1


@pytest.mark.parametrize("target", ["MyProject", "c32d", "c32df5d1d113b318", "myproject@c32df5d1", "MyProject@c32df5d1d113b318"])
def test_connect_target_already_connected_skips_trigger(runner, fake_home, target):
    with patch("cli.commands.instance.run_list_instances",
               return_value=_listing(("MyProject", "c32df5d1d113b318"))):
        result = runner.invoke(instance, ["connect", target])
    assert result.exit_code == 0, result.output
    assert "already connected" in result.output
    assert not (fake_home / ".unity-mcp" / "connect.trigger").exists()


@pytest.mark.parametrize("target", ["c32", "Other@c32df5d1", "MyProject@ffff"])
def test_matches_rejects(target):
    from cli.commands.instance import _matches
    assert not _matches(target, {"project": "MyProject", "hash": "c32df5d1d113b318"})
