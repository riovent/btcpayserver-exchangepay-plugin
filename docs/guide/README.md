# The user guide

This folder is the source of ExchangePay's user guide: a site built with [Jekyll](https://jekyllrb.com)
and the theme [Just the Docs](https://just-the-docs.com). This file is not a page of the site.

## Building it

With Ruby 3.1 or later and Bundler:

```sh
cd docs/guide
bundle install
bundle exec jekyll serve      # the site at http://127.0.0.1:4000, rebuilt when a file changes
bundle exec jekyll build      # the site as files in _site
```

`Gemfile.lock` holds the versions the guide was built with. A link to another page is written
`{% link folder/page.md %}`, so a build fails on a link that leads nowhere.

## What is written by hand and what is made from the code

Most pages are written by hand, beside the code they describe. Three lists and the pages of the
exchanges are not: a class of the plugin's tests makes them from the code, so that they say what the
plugin itself goes by.

| File | Made from |
| --- | --- |
| `_includes/generated/exchanges.md` | every exchange and each of its sites: what it supports |
| `exchanges/<exchange>.md` | one exchange: its sites, what its key needs, how payments are found |
| `_includes/generated/assets.md` | the assets that come with the plugin |
| `_includes/generated/networks.md` | the networks the plugin knows by name |

Each of these files says so in its first lines. Do not edit them. After a change of the code, write
them again and commit what changed:

```sh
cd tests/BTCPayServer.Plugins.ExchangePay.Tests
EXCHANGEPAY_WRITE_GUIDE=1 dotnet test --filter-class "*GuideFromCodeTests"
```

Without the variable the same tests fail when one of the files no longer says what the code says,
when an exchange has no page, and when a settings page does not name a setting by the name the
plugin shows for it.

## The pictures

The pictures of the plugin's pages are not photographs of a screen. The test classes in
`tests/BTCPayServer.Plugins.ExchangePay.Tests/Guide/Scenes` fill one example store, open the plugin's
own pages with it and save what the plugin rendered. `scripts/guide-pictures.py` then lays each saved
page out with BTCPay Server's own style sheets and writes the PNG file. So a picture shows the words
and the layout the plugin has today, with made-up data, and it can be made again after a change:

```sh
cd tests/BTCPayServer.Plugins.ExchangePay.Tests
EXCHANGEPAY_GUIDE_PICTURES=/tmp/guide-pages dotnet test --filter-class "*Scenes"
cd ../..
python3 scripts/guide-pictures.py /tmp/guide-pages docs/guide/assets/images
```

The script needs Python 3 with `weasyprint` and `beautifulsoup4`, `pdftoppm` (poppler) and `convert`
(ImageMagick). It starts no browser and no server. The four pictures of the checkout need one thing
more, because the plugin's part of the checkout is a Vue component that a browser builds: for them
the scene saves the plugin's checkout partial and the data of an invoice, and
`scripts/guide-checkout/render.js` lets Vue render the two to plain markup. That needs `node` and,
once, `npm ci` in `scripts/guide-checkout`. A scene names its picture
(`GuidePictures.Save("accounts-list", page)`) and may show a part of the page only; the head of the
script lists the choices. Without the variable the scenes run as tests like any other.

## The video

The home page and the page "The video, step by step" show one video, `assets/video/exchangepay-how-to-use.mp4`.
It is made from the guide's own pictures: `_data/video.yml` is its storyboard, a list of slides
with a title, a text and mostly one picture each, and `scripts/guide-video.py` draws the slides and
joins them. The video has no sound, so that what it says can be read, searched and changed like the
rest of the guide.

```sh
python3 scripts/guide-video.py --stills /tmp/slides   # every slide as a picture, to look at first
python3 scripts/guide-video.py                        # the video and its poster, into assets/video
```

The script needs Python 3 with `weasyprint`, `pyyaml` and `pillow`, `pdftoppm` and `ffmpeg` with
libx264. Make the video again after a picture it shows or the storyboard has changed, and commit
the two files it writes. A picture that is too tall to read at once glides through its window; the
storyboard's `from` and `to` cut a picture to the part worth showing.

## Publishing it

The workflow `.github/workflows/guide.yml` builds the site and publishes it with GitHub Pages at
<https://riovent.github.io/btcpayserver-exchangepay-plugin/>. It runs when a push to `main` changes a
file of this folder, and it checks first that every link and picture of the built site leads
somewhere.

One thing is done once, by the repository's owner: in the repository's Settings, under Pages, choose
"GitHub Actions" as the source, then start the workflow by hand (Actions, "User guide", "Run
workflow"). From then on a push publishes the guide by itself.

## Conventions

- A page has `title`, `nav_order` and, below the first level, `parent` in its head.
- A note stands above its paragraph as `{: .note }`, `{: .important }`, `{: .warning }` or `{: .new }`.
- A picture is `{% include picture.html file="name.png" alt="..." caption="..." %}` and lies in
  `assets/images/`.
- The versions the pages name come from `_data/version.yml`. Raise them with the plugin's version.
- Words of the plugin's pages are quoted as the pages have them. When a label changes in the code,
  change it here in the same commit.
