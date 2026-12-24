# Recognition accuracy test

Scores the app's own recognition code — `ChunkPlanner`, `ChunkDecoder`,
`CpuTuning`, `SegmentGate`, `RepeatCollapser` — on real audio, on the CPU
engine. `.github/workflows/accuracy.yml` runs it on every pull request that
touches those files and fails when the error rate got measurably worse than
the base branch. The numbers behind the current settings are in
`docs/cpu-accuracy-plan.md`.

```bash
pip install -r tests/accuracy/requirements.txt
python tests/accuracy/prepare.py ko downloads data      # or en
dotnet run -c Release --project tests/accuracy -- model.bin ko data/ko.wav data/ko.marks.json run.json
python tests/accuracy/score.py data/ko.reference.json run.json [other-run.json]
```

What it does not show: a real Korean meeting (the Korean audio is read
speech in a simulated room), any GPU engine, or the speed of a Windows PC.

Audio, both CC BY 4.0, downloaded and never committed:
[AMI Meeting Corpus](https://groups.inf.ed.ac.uk/ami/corpus/) and
[FLEURS](https://huggingface.co/datasets/google/fleurs).
