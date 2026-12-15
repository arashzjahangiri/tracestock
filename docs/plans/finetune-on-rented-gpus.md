# Fine-tuning on rented GPUs, serving locally

> **Status:** research note from 2026-12-15, kept for future reference. It is not a decision yet: when Phase 2 task 8 (`python/finetune`, see [phase-2.md](phase-2.md)) adopts it, record the choice in an ADR. Prices, free quotas and GPU types change often; check them again before you rely on them. The paths below (`finetune/train.py`, `ml/finetune_modal.py`) are examples; in this repository the code belongs in `python/finetune`.

Yes. Rent a GPU only for the training run, download the result, and serve it locally with Ollama. The deployed TraceStock system stays self-hosted, because you rent only the training compute.

## Where to train

- **Kaggle Notebooks (free).** Kaggle Notebooks gives roughly 30 GPU-hours a week with no credit card, capped at 12 hours per session. You get one P100 (16 GB) or two T4s (32 GB combined). Use it for your first LoRA experiments. It is a notebook, so it is hard to automate.
- **Google Colab (free tier).** Google does not promise a GPU type or a fixed quota: Google does not name the GPU. Users report a T4. No published quota. Use it only as a backup.
- **Modal (serverless GPU from Python code).** The Starter plan costs $0 per month and includes $30 of compute credit. Modal bills per second for CPU, memory, and GPU. No idle charges. In that source, an A100 40GB costs $2.10/hr, a T4 costs $0.59/hr. This is the best fit for a repeatable pipeline, because the training job is a Python function that you start from the CLI or from GitHub Actions.
- **RunPod (a full GPU container with SSH, by the hour).** GPUs are billed by the minute. No fees for ingress/egress. One price list shows an RTX 3090, 24GB VRAM, at $0.46/hr on Secure Cloud and $0.22/hr on Community Cloud. Use it when you need a whole machine for some hours, for example to run vLLM for a batch of evals.
- **AWS (SageMaker training jobs or EC2 GPU instances).** You know AWS, and it looks good on a CV. But it takes more setup and costs more for a personal project.

| Stage | Recommended platform |
|---|---|
| Learn Unsloth, first LoRA runs | Kaggle (free) |
| Repeatable fine-tune pipeline | Modal, started from GitHub Actions |
| GPU evals with vLLM | RunPod pod, a few hours at a time |

## How: the pipeline

### 1. Keep the training code independent of the platform

Put the logic in `finetune/train.py`, with one function such as `train_lora(base_model, data_path, output_dir)`. It trains with Unsloth and exports a GGUF file. Then the same code runs on Kaggle, Modal or RunPod. Unsloth can do the export for you: you can export a merged model, LoRA adapter weights, or a GGUF model for local inference, and Unsloth automatically creates the Modelfile that Ollama requires.

### 2. Wrap it with Modal (infrastructure only)

```python
"""Run the explainer LoRA fine-tune on a rented GPU with Modal.

This file describes only the infrastructure. The training logic is in
finetune/train.py, so the same code also runs on Kaggle or RunPod.
"""
import modal

app = modal.App("tracestock-finetune")

image = (
    modal.Image.debian_slim(python_version="3.11")
    .pip_install("unsloth", "trl", "datasets")
    .add_local_python_source("finetune")
)

# Persistent storage for the dataset and the training output.
volume = modal.Volume.from_name("tracestock-models", create_if_missing=True)


@app.function(gpu="L40S", image=image, volumes={"/vol": volume}, timeout=3 * 60 * 60)
def train(base_model: str, run_name: str) -> str:
    # Import here: only the GPU container has Unsloth installed.
    from finetune.train import train_lora

    output_dir = f"/vol/runs/{run_name}"
    train_lora(base_model=base_model, data_path="/vol/data/train.jsonl", output_dir=output_dir)
    volume.commit()
    return output_dir


@app.local_entrypoint()
def main(base_model: str = "unsloth/Qwen2.5-3B-Instruct", run_name: str = "explainer-v1"):
    print(train.remote(base_model, run_name))
```

Upload the dataset once with `modal volume put tracestock-models ./data/train.jsonl data/train.jsonl`. Online Retail II is public data, so you can upload it safely.

### 3. Start the run from GitHub Actions

```yaml
name: finetune
on:
  workflow_dispatch:
    inputs:
      run_name:
        description: Name of the training run
        required: true

jobs:
  train:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-python@v5
        with:
          python-version: "3.11"
      - run: pip install modal
      - name: Run fine-tune on Modal
        # Pass the input through an env var to prevent script injection.
        env:
          RUN_NAME: ${{ inputs.run_name }}
          MODAL_TOKEN_ID: ${{ secrets.MODAL_TOKEN_ID }}
          MODAL_TOKEN_SECRET: ${{ secrets.MODAL_TOKEN_SECRET }}
        run: modal run ml/finetune_modal.py --run-name "$RUN_NAME"
```

### 4. Bring the model home and serve it

```bash
modal volume get tracestock-models runs/explainer-v1/gguf ./models/explainer-v1
cd models/explainer-v1 && ollama create tracestock-explainer -f Modelfile
```

Then add it to LiteLLM, so the rest of TraceStock does not change:

```yaml
model_list:
  - model_name: explainer
    litellm_params:
      model: ollama_chat/tracestock-explainer
      api_base: http://localhost:11434
```

### 5. Record and evaluate

- Save the training config and metrics next to the adapter. After you download them, register the model in your local MLflow.
- Run the same eval set in Langfuse on the base model and on the fine-tuned model. The difference between the two is what you show in the portfolio.
- If the model works in Unsloth but gives bad output in Ollama, check the chat template in the Modelfile first.

## Two practical points

1. **Fine-tune a small model (1.5–3B) for local serving.** The MacBook serves a 7–8B model at only about 1–2 tokens per second. A small fine-tuned model that does as well as a large general model on your narrow task is also a stronger portfolio story.
2. **Cost.** A LoRA run on a 3B model with a few thousand examples will probably take less than an hour on an L40S. That costs a few dollars, so it probably fits inside Modal's free monthly credits.
