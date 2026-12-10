const { readFileSync } = require('node:fs');
const { runInNewContext } = require('node:vm');
const assert = require('node:assert/strict');
const script = readFileSync('wwwroot/js/attendance.js', 'utf8');
const storage = new Map();
function open({ online = true, saved = false, revision = '1' } = {}) {
    const handlers = {};
    const radio = { id: 'present-0', type: 'radio', value: 'true', checked: false, disabled: false };
    const elements = { 'attendance-dirty': {}, 'attendance-network': {}, 'present-0': radio };
    const form = {
        dataset: { saved: String(saved) },
        querySelector: selector => ({ value: selector.includes('RosterToken') ? 'roster' : selector.includes('Revision') ? revision : '2026-12-10' }),
        querySelectorAll: selector => selector === 'input[type=radio]:checked' && radio.checked ? [radio] : [],
        addEventListener: (name, handler) => { handlers[name] = handler; }
    };
    elements['attendance-form'] = form;
    const navigator = { onLine: online };
    runInNewContext(script, {
        document: { getElementById: id => elements[id], addEventListener() {} },
        window: { addEventListener() {} }, navigator,
        location: { pathname: '/Attendance', search: '?teamId=1' },
        sessionStorage: { getItem: k => storage.get(k), setItem: (k, v) => storage.set(k, v), removeItem: k => storage.delete(k) }
    });
    return { radio, handlers, navigator, elements };
}
let page = open({ online: false });
page.radio.checked = true;
page.handlers.change();
assert.equal(storage.size, 1, 'Changing attendance immediately saves a draft');
let prevented = false;
page.handlers.submit({ preventDefault() { prevented = true; } });
assert.ok(prevented, 'Offline submit stays on the form');
page = open();
assert.ok(page.radio.checked, 'Draft survives a failed save and reload');
page.handlers.submit({ preventDefault() { throw Error('Online submit blocked'); } });
assert.equal(storage.size, 1, 'Draft survives until the server confirms success');
page = open({ saved: true, revision: '2' });
assert.equal(storage.size, 0, 'Successful server save clears the draft');
page.radio.checked = true;
page.handlers.change();
page = open({ revision: '3' });
assert.equal(page.radio.checked, false, 'Stale draft does not overwrite a newer revision');
console.log('PASS: attendance drafts, offline retry, confirmed save, and stale revision');
