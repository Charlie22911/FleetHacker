# AI draft review

1. The Windows package includes Marqo. Keep `Marqo-NSFW-384.onnx` beside the executable on a local fixed drive. For optional advanced review, [download both Gemma files](../README.md#download-gemma-for-advanced-ai-review). Gemma requires a CPU with AVX2, FMA and F16C and uses more time and memory than Marqo.
2. Finish or pause your scan, then choose **AI draft check**. Select a model, choose what to flag, and choose **Save and run**. **Save settings** updates the queue from scores already saved. The database remembers each model's settings, with Marqo as the default when the Gemma pair is unavailable.
3. Open **AI suggestions** to inspect flagged items, with the highest scores first by default. Use the usual Compliant or Non-compliant controls to make a decision. A saved decision clears the suggestion. The regular **To be reviewed** queue includes all items awaiting a human decision.

Gemma offers named presets instead of a continuous slider:

| Preset | What it flags |
| --- | --- |
| **More suggestions** (default) | Nudity, suggestive poses, sexualized artwork and unclear images with visible sexual details. |
| **Fewer suggestions** | Nudity and sexualized underwear posing. |
| **Nudity only** | Visible or clearly implied nudity, including artistic nudity. |
| **Custom** | The content you describe in **Find**, excluding matches to **Ignore**. |

The built-in presets instruct Gemma to leave ordinary family, beach, pool and sports photos unflagged, including nonsexualized swimwear. Blur or an obscured chest alone does not justify a flag. Gemma's displayed priorities are review categories, not confidence percentages.

For **Custom**, enter a concrete description in **Find**, such as `Firearms`, and optional exceptions in **Ignore**, such as `Toys and sports equipment`. Choose **?** for examples and prompting help. Ignore matches take priority. Photos and sampled frames are checked individually. Custom rules with exceptions can take longer to check. Rules are saved per database and remain available when you switch presets. Changing the rules requires new scores; unchanged rules can reuse matching saved scores. Human decisions and Marqo scores are preserved. Earlier advanced rules remain usable, and **Saved filter** retains an older filter that does not match a named preset until you choose another option.

Marqo keeps its continuous slider and defaults to 69% for new settings. Lower values show more possible matches; higher values narrow the list. Changing its threshold reuses saved scores. Saved thresholds remain in place. Confirm suggestions yourself: either model can miss content or suggest an ordinary photo.

Choose **Use recommended settings** to load the recommended controls for the selected model, then choose **Save settings** or **Save and run**. Marqo uses 69%. Gemma uses **More suggestions** with **Thorough · 1024 px**. Device preferences and Custom drafts are retained.

**More suggestions** uses a broader rubric for suggestive photos and illustrations. **Fewer suggestions** and **Nudity only** use conservative criteria. Their scores remain separate from the broader rubric, and changing a built-in preset preserves saved Custom rules. The next draft checks unreviewed items that lack scores for the selected rules and image size. See [AI review calibration](AI-Review-Calibration.md) for the measured detection and false-positive tradeoffs.

Use **Scan detail** to choose the maximum image size sent to Gemma:

- **Quick · 256 px** uses saved previews for still images. This is the default.
- **Medium · 512 px** reads larger copies from the original files.
- **Thorough · 1024 px** retains more detail from the original files and can take longer.

The limit applies to the longest side; aspect ratio is preserved and small images are not enlarged. Video and GIF frame samples use the selected size. Medium and Thorough require accessible original files that still match their recorded file information. Unavailable or changed originals remain unscored and are included in the completion summary. Original files are unchanged, and larger copies are not stored in the database.

Each size keeps its own results. After changing the size, choose **Save and run** to check items that have no current score for that mode. Returning to an unchanged mode reuses its saved scores. More detail can help with small features, but does not guarantee that Gemma will detect them. Quick remains the fallback for a database without a saved size; **Use recommended settings** selects Thorough for the broader review preset.

Gemma loads in the background after you open a database on a supported device with both model files. Check the model status in **AI draft check**. A draft uses the loaded worker with the database's saved rules and device setting. Gemma defaults to **Auto**. With a Vulkan 1.2-capable graphics driver and at least 4 GiB of available graphics memory, Auto tries GPU acceleration for image encoding and language inference. It prefers an eligible dedicated GPU over integrated graphics. If the GPU worker fails, the current image is retried on the CPU and the rest of the run stays on the CPU. The progress message shows the active device. Expand **Processing options** and select **CPU only** to skip GPU probing. The database remembers this choice and reuses saved scores across CPU and GPU processing. GPU mode uses the existing Windows graphics driver and remains offline.

The draft check runs locally in a private worker from the same executable. Marqo and Gemma Quick can score still images from saved previews with the source disconnected. Gemma Medium and Thorough read the originals. The AI model makes no network requests.

### Video and GIF draft review

Both Marqo and Gemma can review indexed videos and GIFs with a usable saved preview and an accessible original source. Connect the media source before running the draft. The check samples up to five frames from a video and three from one GIF pass, spaced across the known duration. Identical encoded frames are scored once. The highest frame score determines the item's priority, and you can review it in **AI suggestions**.

The run summary counts motion items it could not read. Reconnect the source and run the draft again to retry them. Frame sampling can miss brief events between samples, so use the score to prioritize manual review.
