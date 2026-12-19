import assert from 'node:assert/strict';
import test from 'node:test';
import { ESLint } from 'eslint';
import stylelint from 'stylelint';

const lint = new ESLint();

async function diagnostics(code, file = 'guard.spec.ts') {
  const [report] = await lint.lintText(code, { filePath: 'src/frontend/' + file });
  return report.messages.map(message => message.ruleId);
}

test('the frontend rules accept clean code', async () => {
  assert.deepEqual(await diagnostics('export const count = 2;'), []);
});

test('the frontend rules reject excessive size, nesting and dependencies', async () => {
  const cases = [
    ['max-lines', '\n'.repeat(501) + 'export const value = 1;'],
    ['max-lines-per-function', 'export function size() {\n' + '\n'.repeat(79) + '}'],
    ['max-params', 'export function sum(a,b,c,d,e,f,g) { return a+b+c+d+e+f+g; }'],
    ['max-depth', 'export function run(a: boolean) {\n' + 'if (a) {\n'.repeat(5) + 'return a;\n' + '}\n'.repeat(6)],
    ['max-len', '//' + 'x'.repeat(139)],
    ['@typescript-eslint/no-explicit-any', 'export let value: any;'],
  ];
  for (const [rule, code] of cases) {
    assert.ok((await diagnostics(code)).includes(rule), rule);
  }
});

test('template and style checks are active', async () => {
  assert.ok((await diagnostics('<img src="photo">', 'page.html')).includes('@angular-eslint/template/alt-text'));
  const report = await stylelint.lint({code: 'a { color: #xyz; }', codeFilename: 'src/frontend/page.scss'});
  assert.ok(report.results[0].warnings.some(w => w.rule === 'color-no-invalid-hex'));
});

test('components require a separate HTML file even with an import alias', async () => {
  const rule = 'messagebridge/external-template';
  const component = metadata =>
    "import { Component as View } from '@angular/core';\n@View({" + metadata + "})\nexport class Example {}";
  for (const invalid of ["template: '<p>inline</p>'", "'template': content", "templateUrl: './app.ts'", '']) {
    assert.ok((await diagnostics(component(invalid))).includes(rule));
  }
  assert.ok(!(await diagnostics(component("templateUrl: './app.html'"))).includes(rule));
});

test('function count includes methods, callbacks and free functions', async () => {
  const rule = 'messagebridge/function-count';
  const code = 'export class Example { run() { return [1].map(n => n); } }\n'
    + Array.from({ length: 18 }, (_, i) => 'export function f' + i + '() { return 1; }').join('\n');
  assert.ok(!(await diagnostics(code)).includes(rule));
  assert.ok((await diagnostics(code + '\nexport const extra = () => 1;')).includes(rule));
});
