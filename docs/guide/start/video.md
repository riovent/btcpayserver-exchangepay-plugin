---
title: The video, step by step
parent: Getting started
nav_order: 5
---

# The video, step by step

The video goes from installing the plugin to a paid invoice in under four minutes, and ends with
what else the plugin can do. It has no sound: every step is written on the screen. This page has
the same steps in writing, each with the page of the guide that says more.

{% include video.html caption="How to use ExchangePay. The pictures show a made-up store." %}

[The video as a file]({{ '/assets/video/' | append: site.data.video.file | relative_url }}), to
download it or to pass its address on.

## The steps

{% for slide in site.data.video.slides -%}
{%- assign more = site.pages | where: "path", slide.page | first -%}
{{ forloop.index }}. **{{ slide.title }}.**
{%- if slide.lines %} {{ slide.lines | join: ". " | append: "." | replace: "..", "." }}{% endif %} {{ slide.text }}
{%- if slide.steps %} {{ slide.steps | join: " " }}{% endif %}
{%- if more and more.url != page.url and more.url != "/" %} More: [{{ more.title }}]({{ more.url | relative_url }}).{% endif %}
{% endfor %}

## How the video is made

The video is made from this guide's own pictures and from a list of its slides, by a script in the
plugin's repository. When a page of the plugin changes, its picture is made again and the video
with it. The guide's `README.md` says how.
