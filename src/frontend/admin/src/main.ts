import { bootstrapApplication } from '@angular/platform-browser';
import { App } from './app/app';
import { appConfig } from './app/app.config';
import { captureHandoff } from './app/core/invitation';

captureHandoff();
void bootstrapApplication(App, appConfig);
