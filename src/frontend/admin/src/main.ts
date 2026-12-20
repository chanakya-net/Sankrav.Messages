import { bootstrapApplication } from '@angular/platform-browser';
import { App } from './app/app';
import { appConfig } from './app/app.config';
import { captureInvitation } from './app/core/invitation';

captureInvitation();
void bootstrapApplication(App, appConfig);
