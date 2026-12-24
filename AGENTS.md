# Working on this repo

## Goal

Write an SD card, put it in a Raspberry Pi 4, turn it on. It plays one video in a smooth loop, full screen, with no network. The same steps work for every Pi in a batch.

Everything else is optional.

## Keep it simple

- Do only what was asked. Suggest extras in one sentence; don't build them.
- Prefer removing or changing something over adding a new setting, service, script or file.
- If a feature isn't needed to play the video, a failure in it must never stop or delay the video.
- Keep the fan self-test at every boot. Its 5 seconds before the video are intended; if the test fails, the video must still start.
- Keep it generic: nothing tied to one video or theme.

## When something breaks

1. Read the logs in the `videoloop` folder on the card's boot partition before naming a cause. Ask for them if you don't have them.
2. Explain the cause in a few plain sentences, and say what is known and what is a guess.
3. Wait for a go-ahead before fixing it. Then make the smallest fix.

## Saying it works

Tests and emulators don't prove it works on a Pi. Until it has run on a real one, say "not tested on a real Pi" and give one short check to do there.

## Style

- Short answers, short docs, small pull requests.
- C#: follow `.editorconfig`. Comment magic numbers and hard-to-follow code, not the obvious.
- Commands and docs use paths relative to the repo root, never a user folder.
