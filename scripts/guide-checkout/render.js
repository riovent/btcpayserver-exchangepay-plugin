#!/usr/bin/env node
'use strict';
/*
 * Renders the plugin's checkout component to static HTML, for the pictures of the user guide.
 *
 *     node scripts/guide-checkout/render.js <saved page>
 *
 * The plugin's part of BTCPay Server's checkout is a Vue component. The server gives the browser the
 * component's template, its texts and its script (Views/Shared/ExchangePay/ExchangePayCheckout.cshtml)
 * and the data of the invoice, and the browser draws the rest. The scenes of the class CheckoutScenes
 * save exactly that: the partial as the server rendered it, and the data as JSON in
 *
 *     <script type="application/json" id="picture-model">   the model the component is given
 *     <script type="application/json" id="picture-state">   optional: values of the component's own
 *                                                           state that presses of the payer left
 *
 * This script runs the partial's own script, takes the component it registers, and lets Vue's
 * renderer for servers render that component with the saved model. It prints the partial's style
 * blocks and after them the markup a browser would have built. No browser is started and nothing is
 * requested: a renderer for servers runs no "mounted" hook and no handler of a press.
 *
 * scripts/guide-pictures.py calls this script for a saved page whose frame is "checkout".
 * Needs node and the packages named in package.json next to this file ("npm install" there, once).
 */

// BTCPay Server's checkout loads the production build of Vue (vendor/vuejs/vue.min.js). The other
// build wraps a component for the sake of its warnings, and a name the template takes from the page
// and not from the component, such as qrOptions, is then no longer found.
process.env.NODE_ENV = 'production';

const fs = require('fs');
const path = require('path');
const vm = require('vm');
const Vue = require('vue');
const QRCode = require('qrcode');
const { createRenderer } = require('vue-server-renderer');

const repository = path.resolve(__dirname, '..', '..');
const checkoutPage = path.join(repository, 'submodules', 'btcpayserver', 'BTCPayServer', 'Views', 'UIInvoice', 'Checkout.cshtml');

function fail (message) {
    process.stderr.write('render.js: ' + message + '\n');
    process.exit(1);
}

/** The blocks of one kind (script or style) of the saved page, in the order they stand in it. */
function blocks (html, tag) {
    const found = [];
    const pattern = new RegExp('<' + tag + '\\b([^>]*)>([\\s\\S]*?)</' + tag + '\\s*>', 'g');
    for (let block = pattern.exec(html); block; block = pattern.exec(html))
        found.push({ attributes: block[1], text: block[2], start: block.index, end: pattern.lastIndex });
    return found;
}

const holdsJson = script => /\btype="application\/json"/.test(script.attributes);

/** What the JSON block of this id holds. Nothing when the saved page has no such block. */
function json (scripts, id) {
    const block = scripts.find(script => holdsJson(script) && script.attributes.includes('id="' + id + '"'));
    return block ? JSON.parse(block.text) : undefined;
}

/**
 * The text inside the template element of this id, which is what a browser hands to Vue for the
 * template "#id", and where the element stands. The element holds template elements of its own
 * (groups with a v-if), so its end is counted out.
 */
function templateOf (html, id) {
    const start = new RegExp('<template\\b[^>]*\\bid="' + id.replace(/[^\w-]/g, '\\$&') + '"[^>]*>').exec(html);
    if (!start) fail('the saved page has no <template id="' + id + '">.');
    const tags = /<template\b[^>]*>|<\/template\s*>/g;
    tags.lastIndex = start.index + start[0].length;
    let open = 1;
    for (let tag = tags.exec(html); tag; tag = tags.exec(html)) {
        open += tag[0].startsWith('</') ? -1 : 1;
        if (open === 0) return { text: html.slice(start.index + start[0].length, tag.index), start: start.index, end: tags.lastIndex };
    }
    return fail('the <template id="' + id + '"> of the saved page has no end.');
}

/**
 * The options BTCPay Server's checkout page gives every QR code. They are a constant of that page's
 * own script, and the template of a payment method names it. Read from the page, they are BTCPay
 * Server's and not a copy kept here.
 */
function qrOptionsOfThePage () {
    const found = /const qrOptions = (\{[^;\n]*\});/.exec(fs.readFileSync(checkoutPage, 'utf8'));
    if (!found) fail('BTCPay Server\'s Checkout.cshtml no longer says "const qrOptions = {...};".');
    return vm.runInNewContext('(' + found[1] + ')');
}

/**
 * Stands in for BTCPay Server's <qrcode> component (vendor/vue-qrcode). That component renders an
 * empty element and draws the code into it once the element is in the page, which never happens
 * here. This one takes the same properties and puts the drawing into the element while it renders:
 * the code of the same value with the same options, as SVG text from the library the component is
 * built on. The component makes SVG text for every tag but "canvas" and "img".
 */
const Qrcode = {
    name: 'qrcode',
    props: { value: null, options: Object, tag: { type: String, default: 'canvas' } },
    render (h) {
        if (this.tag === 'canvas' || this.tag === 'img') fail('a QR code is drawn here as SVG text only, and the template asks for <' + this.tag + '>.');
        let drawing = null;
        QRCode.toString(String(this.value), Object.assign({}, this.options, { type: 'svg' }), (error, svg) => {
            if (error) throw error;
            drawing = svg;
        });
        if (!drawing) fail('the QR code of "' + this.value + '" was not drawn at once.');
        return h(this.tag, { domProps: { innerHTML: drawing.trim() } });
    }
};

const file = process.argv[2];
if (!file) fail('name the saved page: node render.js <saved page>');
const page = fs.readFileSync(file, 'utf8');
const scripts = blocks(page, 'script');
const model = json(scripts, 'picture-model');
if (!model) fail('the saved page has no <script type="application/json" id="picture-model">.');
const state = json(scripts, 'picture-state');

// The partial's script runs as it is, in a world of its own that has the two names the script uses
// while it is read: Vue, of which it calls "component" once, and the QR component it hands on to
// its own. "Vue.component" only writes down what it is given. What the script names inside its
// handlers (fetch, timers, the document) is never looked for, because no handler runs.
const registered = [];
const world = vm.createContext({
    Vue: { component: (name, options) => { registered.push({ name, options }); } },
    VueQrcode: Qrcode
});
for (const script of scripts.filter(script => !holdsJson(script)))
    vm.runInContext(script.text, world, { filename: path.basename(file) });
if (registered.length !== 1) fail('the script of the saved page registered ' + registered.length + ' components, and one was expected.');
const { name, options } = registered[0];

// In a browser Vue reads the template "#id" out of the page. A renderer for servers has no page to
// read, so the text of that element is handed over in its place.
if (typeof options.template !== 'string' || !options.template.startsWith('#')) fail('the component\'s template was expected to be the id of an element.');
const template = templateOf(page, options.template.slice(1));
options.template = template.text;

// The state that presses of the payer left behind. Every name has to be one the component's own
// data() has: a state the component no longer knows stops the picture and is not left out silently.
if (state) {
    const initial = options.data;
    options.data = function () {
        const data = initial.call(this, this);
        for (const key of Object.keys(state)) {
            if (!Object.prototype.hasOwnProperty.call(data, key)) fail('the component has no state named "' + key + '".');
            data[key] = state[key];
        }
        return data;
    };
}

// The page's own constant, in the place where the template finds it in a browser: beside the
// component, as a name of the page.
globalThis.qrOptions = qrOptionsOfThePage();

Vue.component(name, options);
// The properties BTCPay Server's page gives the component of a payment method (Views/UIInvoice/Checkout.cshtml):
// the model, and what the page knows about NFC before anything was scanned, in a browser without NFC.
const app = new Vue({
    render: h => h(name, { props: { model, nfcScanning: false, nfcSupported: false, nfcErrorMessage: null, nfcWarningMessage: null } })
});

createRenderer().renderToString(app).then(html => {
    // The style blocks of the partial stand outside the template. They belong to the page and go with the markup.
    const styles = blocks(page, 'style')
        .filter(style => style.end <= template.start || style.start >= template.end)
        .map(style => '<style>' + style.text + '</style>');
    // A renderer for servers marks the markup for the browser that is to take it over. No browser does.
    process.stdout.write(styles.join('\n') + '\n' + html.replace(' data-server-rendered="true"', '') + '\n');
}, error => fail(error && error.stack ? error.stack : String(error)));
