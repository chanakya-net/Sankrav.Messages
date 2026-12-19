import { Injectable, signal } from '@angular/core';

interface Question {
  title: string;
  description: string;
  choices: string[];
  resolve: (answer: number) => void;
}

@Injectable({ providedIn: 'root' })
export class Dialog {
  readonly question = signal<Question | null>(null);

  ask(title: string, description: string, choices: string[]): Promise<number> {
    this.close();
    return new Promise(resolve => this.question.set({ title, description, choices, resolve }));
  }

  close(answer = 0): void {
    this.question()?.resolve(answer);
    this.question.set(null);
  }
}
